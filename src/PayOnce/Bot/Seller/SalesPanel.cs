using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using PayOnce.Analytics;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PayOnce.Bot.Seller;

public enum SellerView
{
    Summary,
    Funnel,
    Failures,
    Chart,
    Ai,
    Excel,
}

/// <summary>/admin and /stats open the seller panel.</summary>
public sealed class SellerCommand(SalesPanel panel) : ICommandHandler
{
    public IReadOnlyCollection<string> Commands => ["/admin", "/stats"];
    public bool OwnerOnly => true;

    public Task HandleAsync(MessageContext context, CancellationToken ct) => panel.OpenAsync(context.ChatId, ct);
}

/// <summary>
/// Sales views of the seller panel: one message edited in place, so the chat does not fill up.
/// Charts and Excel files are sent as separate messages.
/// </summary>
public sealed class SalesPanel(
    ITelegramBotClient bot,
    AnalyticsService analytics,
    AiInsightsService ai,
    Reports reports,
    IOptions<ProductOptions> product,
    TimeProvider time) : ICallbackHandler
{
    public const string Prefix = "adm";
    public const string OpenCallback = "adm:open";
    private static readonly int[] Periods = [7, 30, 90];
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public bool CanHandle(string data) => data == OpenCallback || TryParse(data, out _, out _);
    public bool OwnerOnly => true;

    public static string Data(SellerView view, int days) => $"{Prefix}:{(int)view}:{days}";

    public async Task OpenAsync(long chatId, CancellationToken ct)
    {
        var summary = await analytics.GetSummaryAsync(30, ct);
        await bot.SendMessage(chatId, Render(SellerView.Summary, summary), ParseMode.Html,
            replyMarkup: Keyboard(SellerView.Summary, 30), cancellationToken: ct);
    }

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        var chatId = context.ChatId;
        if (context.Data == OpenCallback || !TryParse(context.Data, out var view, out var days))
        {
            await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
            await OpenAsync(chatId, ct);
            return;
        }

        var summary = await analytics.GetSummaryAsync(days, ct);
        switch (view)
        {
            case SellerView.Chart:
                await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
                await bot.SendChatAction(chatId, ChatAction.UploadPhoto, cancellationToken: ct);
                await using (var png = new MemoryStream(Reports.RevenueChart(summary)))
                    await bot.SendPhoto(chatId, InputFile.FromStream(png, "revenue.png"),
                        caption: $"📈 Выручка по дням за {days} дн.", cancellationToken: ct);
                break;

            case SellerView.Excel:
                await bot.AnswerCallbackQuery(context.Query.Id, "Готовлю файл…", cancellationToken: ct);
                await bot.SendChatAction(chatId, ChatAction.UploadDocument, cancellationToken: ct);
                var fileName = $"payonce-{days}d-{time.GetUtcNow():yyyy-MM-dd}.xlsx";
                await using (var xlsx = new MemoryStream(await reports.ExcelAsync(summary, ct)))
                    await bot.SendDocument(chatId, InputFile.FromStream(xlsx, fileName),
                        caption: $"📥 Продажи за {days} дн.: сводка, заказы, выручка по дням, покупатели", cancellationToken: ct);
                break;

            case SellerView.Ai:
                await bot.AnswerCallbackQuery(context.Query.Id, "Анализирую…", cancellationToken: ct);
                await bot.SendChatAction(chatId, ChatAction.Typing, cancellationToken: ct);
                var insight = await ai.AnalyzeAsync(summary, ct);
                await EditAsync(context.Message, $"🤖 <b>AI-разбор за {days} дн.</b>\n\n{BotUi.Html(insight)}", view, days, ct);
                break;

            default:
                await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
                await EditAsync(context.Message, Render(view, summary), view, days, ct);
                break;
        }
    }

    private async Task EditAsync(Message message, string text, SellerView view, int days, CancellationToken ct)
    {
        try
        {
            await bot.EditMessageText(message.Chat.Id, message.Id, text, ParseMode.Html,
                replyMarkup: Keyboard(view, days), cancellationToken: ct);
        }
        catch (ApiRequestException ex) when (ex.Message.Contains("message is not modified"))
        {
            // The same button was pressed twice: nothing to update.
        }
    }

    private string Render(SellerView view, AnalyticsSummary s) => view switch
    {
        SellerView.Funnel => RenderFunnel(s),
        SellerView.Failures => RenderFailures(s),
        _ => RenderSummary(s),
    };

    private static string RenderSummary(AnalyticsSummary s)
    {
        var started = s.Funnel[0].Users;
        var sb = new StringBuilder();
        sb.AppendLine($"📊 <b>Сводка за {s.Days} дн.</b>").AppendLine();
        sb.AppendLine($"Выручка: <b>{BotUi.Rub(s.RevenueKopecks)}</b> · {s.Payments} оплат");
        sb.AppendLine($"Спасено после отказа: <b>{BotUi.Rub(s.RecoveredRevenueKopecks)}</b> · {s.RecoveredPayments} чел. оплатили со 2-й попытки");
        sb.AppendLine($"Конверсия в оплату: <b>{(started > 0 ? ((double)s.Payments / started).ToString("P1", Ru) : "—")}</b> от открывших бота");
        sb.AppendLine($"Успешных платежей: {(s.PaymentSuccessRate is { } r ? r.ToString("P1", Ru) : "—")}");
        sb.AppendLine($"Отсечено дублей уведомлений: {s.DuplicatesBlocked}");
        return sb.ToString();
    }

    private string RenderFunnel(AnalyticsSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"🔻 <b>Воронка за {s.Days} дн.</b> <i>(люди, не клики)</i>").AppendLine();
        foreach (var stage in s.Funnel)
            sb.AppendLine($"{BotUi.Html(stage.Title)} — <b>{stage.Users}</b>" +
                (stage.ConversionFromPrevious is { } c ? $" ({c.ToString("P1", Ru)})" : ""));

        if (s.BiggestLeak() is { } leak)
            sb.AppendLine().AppendLine($"⚠️ Больше всего теряем между шагами «{BotUi.Html(leak.From.Title)}» и «{BotUi.Html(leak.To.Title)}»: " +
                $"{leak.LostUsers} чел. ≈ {BotUi.Rub(leak.LostUsers * product.Value.PriceKopecks)} по цене продукта");
        return sb.ToString();
    }

    private static string RenderFailures(AnalyticsSummary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"❌ <b>Почему не проходят оплаты ({s.Days} дн.)</b>").AppendLine();
        var total = s.FailureReasons.Sum(r => r.Count);
        if (total == 0)
            sb.AppendLine("Отказов не было.");
        foreach (var reason in s.FailureReasons)
            sb.AppendLine($"{BotUi.Html(Capitalize(reason.Title))} — <b>{reason.Count}</b> ({((double)reason.Count / total).ToString("P0", Ru)})");

        sb.AppendLine().AppendLine($"После отказа бот предлагает оплатить ещё раз. Так спасено <b>{BotUi.Rub(s.RecoveredRevenueKopecks)}</b>: {s.RecoveredPayments} чел. оплатили со 2-й попытки.");
        return sb.ToString();
    }

    private static InlineKeyboardMarkup Keyboard(SellerView current, int days)
    {
        // Chart, Excel and AI are actions; the period buttons keep showing the last text view.
        var textView = current is SellerView.Funnel or SellerView.Failures ? current : SellerView.Summary;

        InlineKeyboardButton Button(string title, SellerView view) =>
            InlineKeyboardButton.WithCallbackData((view == current ? "• " : "") + title, Data(view, days));

        return new InlineKeyboardMarkup()
            .AddButton(Button("📊 Сводка", SellerView.Summary))
            .AddButton(Button("🔻 Воронка", SellerView.Funnel))
            .AddButton(Button("❌ Отказы", SellerView.Failures))
            .AddNewRow()
            .AddButton(Button("📈 График", SellerView.Chart))
            .AddButton(Button("🤖 AI-разбор", SellerView.Ai))
            .AddButton(Button("📥 Excel", SellerView.Excel))
            .AddNewRow()
            .AddButton("👥 Покупатели и напоминания", CustomersPanel.OpenCallback)
            .AddNewRow()
            .AddButtons(Periods
                .Select(p => InlineKeyboardButton.WithCallbackData((p == days ? "✓ " : "") + $"{p} дн.", Data(textView, p)))
                .ToArray());
    }

    private static bool TryParse(string data, out SellerView view, out int days)
    {
        view = default;
        days = 30;
        var parts = data.Split(':');
        if (parts.Length != 3 || parts[0] != Prefix
            || !int.TryParse(parts[1], out var v) || !Enum.IsDefined((SellerView)v)
            || !int.TryParse(parts[2], out days) || !Periods.Contains(days))
            return false;

        view = (SellerView)v;
        return true;
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], Ru) + s[1..];
}
