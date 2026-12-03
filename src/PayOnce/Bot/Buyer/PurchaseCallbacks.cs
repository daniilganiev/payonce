using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Customers;
using PayOnce.Data;
using PayOnce.Payments;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PayOnce.Bot.Buyer;

/// <summary>"Buy": creates or reuses the order and hands the buyer to the payment provider.</summary>
public sealed class BuyCallback(
    ITelegramBotClient bot,
    AppDbContext db,
    CustomerTracker tracker,
    OrderService orders,
    IPaymentProvider payments,
    IOptions<ProductOptions> product) : ICallbackHandler
{
    public bool CanHandle(string data) => data is BotUi.BuyCallback or BotUi.BuyAgainCallback;
    public bool OwnerOnly => false;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        var chatId = context.ChatId;
        await tracker.TrackAsync(chatId, FunnelStep.ClickedBuy, context.From, ct);
        var customer = await db.Customers.AsNoTracking().FirstAsync(c => c.ChatId == chatId, ct);
        var hasAccess = await orders.HasActiveAccessAsync(customer, ct);
        var buyAgain = context.Data == BotUi.BuyAgainCallback && payments.IsTestMode;

        if (hasAccess && !buyAgain)
        {
            await bot.AnswerCallbackQuery(context.Query.Id, "Уже оплачено", cancellationToken: ct);
            await bot.SendMessage(chatId, "Вы это уже купили 🙂", replyMarkup: BotUi.AlreadyBought(payments.IsTestMode), cancellationToken: ct);
            return;
        }

        var order = buyAgain ? await orders.CreateAsync(chatId, ct) : await orders.GetOrCreateUnpaidAsync(chatId, ct);
        var renewal = customer.ModulesUnlocked > 0 && !hasAccess;
        var intro = (renewal ? $"Продление доступа на {product.Value.AccessDays} дн. Прогресс сохранится.\n" : "") +
                    $"К оплате: <b>{BotUi.Rub(order.AmountKopecks)}</b>";

        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);

        var link = await payments.CreatePaymentLinkAsync(order, ct);
        if (link is not null)
        {
            await bot.SendMessage(chatId, intro, ParseMode.Html,
                replyMarkup: new InlineKeyboardMarkup().AddButton(InlineKeyboardButton.WithUrl("💳 Оплатить", link)), cancellationToken: ct);
            return;
        }

        await bot.SendMessage(chatId, intro + "\n\nВыберите результат платежа (тест):",
            ParseMode.Html, replyMarkup: BotUi.PaymentOutcomes(order.Id), cancellationToken: ct);
    }
}

/// <summary>Test mode only: the buyer picks how the payment ends, the test provider reports it by webhook.</summary>
public sealed class TestOutcomeCallback(
    ITelegramBotClient bot,
    CustomerTracker tracker,
    OrderService orders,
    IPaymentProvider payments) : ICallbackHandler
{
    // Only the test provider can be told how a payment ends; with a real provider these buttons do nothing.
    public bool CanHandle(string data) => payments is TestPaymentProvider && BotUi.TryParsePay(data, out _, out _);
    public bool OwnerOnly => false;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        BotUi.TryParsePay(context.Data, out var orderId, out var card);
        var order = await orders.FindAsync(orderId, context.ChatId, ct);
        if (order is null || order.Status == OrderStatus.Paid)
        {
            await bot.AnswerCallbackQuery(context.Query.Id, order is null ? "Заказ не найден" : "Заказ уже оплачен", cancellationToken: ct);
            return;
        }

        await tracker.TrackAsync(context.ChatId, FunnelStep.PaymentAttempted, context.From, ct);

        // Remove the outcome buttons so the same message cannot start a second charge.
        await bot.EditMessageReplyMarkup(context.ChatId, context.Message.Id, replyMarkup: null, cancellationToken: ct);
        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
        // Said before charging: in OnRequest mode the charge completes inside this call, result message included.
        await bot.SendMessage(context.ChatId, "⏳ Платёж обрабатывается…", cancellationToken: ct);
        await ((TestPaymentProvider)payments).ChargeAsync(new ChargeRequest(order.Id, order.AmountKopecks, card), ct);
    }
}
