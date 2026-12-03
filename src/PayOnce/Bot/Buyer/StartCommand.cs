using Microsoft.Extensions.Options;
using PayOnce.Customers;
using PayOnce.Data;
using PayOnce.Payments;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Bot.Buyer;

/// <summary>
/// Telegram file id of the uploaded product cover. The image is uploaded to Telegram once in the bot's life:
/// the id is kept in memory and in the database, so a new instance does not upload it again.
/// </summary>
public sealed class ProductImageCache
{
    public string? FileId { get; set; }
    public string? Key { get; set; }
}

/// <summary>/start: the product card with cover, price and the buy button (plus seller mode for the owner).</summary>
public sealed class StartCommand(
    ITelegramBotClient bot,
    AppDbContext db,
    CustomerTracker tracker,
    OwnerAccess owner,
    IPaymentProvider payments,
    ProductImageCache imageCache,
    IWebHostEnvironment environment,
    IOptions<ProductOptions> productOptions) : ICommandHandler
{
    public IReadOnlyCollection<string> Commands => ["/start"];
    public bool OwnerOnly => false;

    public async Task HandleAsync(MessageContext context, CancellationToken ct)
    {
        await tracker.TrackAsync(context.ChatId, FunnelStep.Started, context.From, ct);

        var product = productOptions.Value;
        var caption =
            $"<b>{BotUi.Html(product.Title)}</b>\n\n{BotUi.Html(product.Description)}\n\n" +
            $"Цена: <b>{BotUi.Rub(product.PriceKopecks)}</b>" +
            (payments.IsTestMode ? "\n\n<i>Тестовый режим: деньги не списываются.</i>" : "");

        var keyboard = BotUi.BuyButton(product.PriceKopecks, payments.IsTestMode);
        if (owner.IsOwner(context.ChatId))
            keyboard.AddNewRow().AddButton("🔐 Режим продавца", Seller.SalesPanel.OpenCallback);

        var imagePath = string.IsNullOrWhiteSpace(product.ImagePath) ? null : Path.Combine(environment.ContentRootPath, product.ImagePath);
        if (imagePath is null || !System.IO.File.Exists(imagePath))
        {
            await bot.SendMessage(context.ChatId, caption, ParseMode.Html, replyMarkup: keyboard, cancellationToken: ct);
            return;
        }

        // The key changes with the file, so replacing the cover uploads the new one.
        var file = new System.IO.FileInfo(imagePath);
        var stateKey = $"product-image:{file.Name}:{file.Length}";
        if (imageCache.Key != stateKey)
        {
            imageCache.Key = stateKey;
            imageCache.FileId = (await db.AppState.FindAsync([stateKey], ct))?.Value;
        }

        if (imageCache.FileId is { } fileId)
        {
            await bot.SendPhoto(context.ChatId, InputFile.FromFileId(fileId), caption: caption, parseMode: ParseMode.Html,
                replyMarkup: keyboard, cancellationToken: ct);
            return;
        }

        await using var stream = System.IO.File.OpenRead(imagePath);
        var sent = await bot.SendPhoto(context.ChatId, InputFile.FromStream(stream, Path.GetFileName(imagePath)),
            caption: caption, parseMode: ParseMode.Html, replyMarkup: keyboard, cancellationToken: ct);
        imageCache.FileId = sent.Photo?.LastOrDefault()?.FileId;
        if (imageCache.FileId is not null)
        {
            db.AppState.Add(new AppState { Key = stateKey, Value = imageCache.FileId });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (Microsoft.EntityFrameworkCore.DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                // Another instance uploaded the same cover at the same time; either id works.
            }
        }
    }
}
