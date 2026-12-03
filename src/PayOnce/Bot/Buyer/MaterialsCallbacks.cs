using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Data;
using PayOnce.Payments;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Bot.Buyer;

/// <summary>"My materials" and "I finished module N": shows progress and unlocks the next module.</summary>
public sealed class MaterialsCallback(
    ITelegramBotClient bot,
    AppDbContext db,
    OrderService orders,
    IOptions<ProductOptions> productOptions) : ICallbackHandler
{
    public bool CanHandle(string data) =>
        data == BotUi.MyMaterialsCallback || data.StartsWith(BotUi.ModulePrefix + ":", StringComparison.Ordinal);

    public bool OwnerOnly => false;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        var product = productOptions.Value;
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.ChatId == context.ChatId, ct);
        if (customer is null || !await orders.HasActiveAccessAsync(customer, ct))
        {
            await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
            await bot.SendMessage(context.ChatId, "Доступ закончился. Продлите его — прогресс сохранится.",
                replyMarkup: BotUi.Reminder(Segment.Expired), cancellationToken: ct);
            return;
        }

        string? header = null;
        var total = product.Modules.Count;

        // Only the current module can be marked as finished, so an old button cannot skip ahead.
        if (context.Data.Split(':') is [_, var n] && int.TryParse(n, out var finished)
            && finished == customer.ModulesUnlocked && finished < total)
        {
            customer.ModulesUnlocked = finished + 1;
            await db.SaveChangesAsync(ct);
            header = customer.ModulesUnlocked == total
                ? "🎉 Отлично! Открыт последний модуль."
                : $"🎉 Отлично! Открыт модуль {customer.ModulesUnlocked}.";
        }

        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
        var (text, keyboard) = BotUi.Progress(product, customer.ModulesUnlocked, customer.AccessUntil, header);
        await bot.SendMessage(context.ChatId, text, ParseMode.Html, replyMarkup: keyboard, cancellationToken: ct);
    }
}

/// <summary>"Do not send reminders": honoured by every future reminder.</summary>
public sealed class OptOutCallback(ITelegramBotClient bot, AppDbContext db) : ICallbackHandler
{
    public bool CanHandle(string data) => data == BotUi.OptOutCallback;
    public bool OwnerOnly => false;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        await db.Customers.Where(c => c.ChatId == context.ChatId)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.RemindersOptOut, true), ct);
        await bot.AnswerCallbackQuery(context.Query.Id, "Готово: напоминаний больше не будет", showAlert: true, cancellationToken: ct);
    }
}
