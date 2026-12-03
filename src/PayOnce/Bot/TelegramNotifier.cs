using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Data;
using PayOnce.Delivery;
using PayOnce.Payments;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Bot;

public sealed class TelegramNotifier(
    ITelegramBotClient bot,
    AppDbContext db,
    TelegramRateLimiter limiter,
    CommunityInvites invites,
    IPaymentProvider payments,
    IOptions<ProductOptions> product) : ICustomerNotifier
{
    public async Task SendAccessAsync(long chatId, bool renewal, CancellationToken ct)
    {
        var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.ChatId == chatId, ct);
        var header = renewal
            ? "✅ <b>Оплата прошла, доступ продлён!</b> Прогресс сохранён — продолжайте с того места, где остановились."
            : "✅ <b>Оплата прошла!</b> Добро пожаловать 🙌" + (payments.IsTestMode ? "\n<i>Тестовый режим: деньги не списывались.</i>" : "");

        // A new buyer gets an invite to the group; on renewal they are already there.
        var invite = renewal ? null : await invites.CreateAsync(chatId, ct);
        var (text, keyboard) = BotUi.Progress(product.Value, customer?.ModulesUnlocked ?? 1, customer?.AccessUntil, header, invite);

        await limiter.SendAsync(chatId, () =>
            bot.SendMessage(chatId, text, ParseMode.Html, replyMarkup: keyboard, cancellationToken: ct), ct);
    }

    public async Task SendPaymentFailedAsync(long chatId, Guid orderId, string? reason, CancellationToken ct)
    {
        var text =
            $"❌ <b>Оплата не прошла:</b> {BotUi.Html(FailureReasons.Describe(reason))}.\n\n" +
            "Такое бывает — попробуйте ещё раз:";
        await limiter.SendAsync(chatId, () =>
            bot.SendMessage(chatId, text, ParseMode.Html, replyMarkup: BotUi.PaymentOutcomes(orderId), cancellationToken: ct), ct);
    }

    public Task SendReminderAsync(long chatId, string text, Segment segment, CancellationToken ct) =>
        limiter.SendAsync(chatId, () =>
            bot.SendMessage(chatId, text, replyMarkup: BotUi.Reminder(segment), cancellationToken: ct), ct);
}
