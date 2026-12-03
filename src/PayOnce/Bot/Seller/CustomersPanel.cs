using System.Text;
using Microsoft.Extensions.Options;
using PayOnce.Analytics;
using PayOnce.Customers;
using PayOnce.Data;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace PayOnce.Bot.Seller;

/// <summary>Customers by funnel stage: lists, Excel export and the reminder flow.</summary>
public sealed class CustomersPanel(
    ITelegramBotClient bot,
    SegmentService segments,
    ReminderService reminders,
    Reports reports,
    IOptions<ProductOptions> product,
    IOptions<ReminderOptions> reminderOptions,
    TimeProvider time) : ICallbackHandler
{
    public const string Prefix = "cus";
    public const string OpenCallback = "cus:open";
    private const int ListLimit = 15;

    public bool CanHandle(string data) => data.StartsWith(Prefix + ":", StringComparison.Ordinal);
    public bool OwnerOnly => true;

    public async Task HandleAsync(CallbackContext context, CancellationToken ct)
    {
        var parts = context.Data.Split(':');
        var action = parts[1];
        var arg = parts.Length > 2 ? parts[2] : "";

        if (action is "seg" or "dl" or "rem" && int.TryParse(arg, out var s) && Enum.IsDefined((Segment)s))
        {
            await HandleSegmentAsync(context, action, (Segment)s, ct);
            return;
        }

        if (action is "rp" or "rt" or "rc" or "rx" && Guid.TryParseExact(arg, "N", out var draftId))
        {
            await HandleDraftAsync(context, action, draftId, ct);
            return;
        }

        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
        await EditAsync(context.Message, await RenderSegmentsAsync(ct), SegmentsKeyboard(), ct);
    }

    /// <summary>Shows the reminder exactly as recipients get it, then asks for the final confirmation.</summary>
    public async Task SendPreviewAsync(long chatId, ReminderDraft draft, CancellationToken ct)
    {
        await bot.SendMessage(chatId, draft.Text, replyMarkup: BotUi.Reminder(draft.Segment), cancellationToken: ct);

        var audience = await reminders.AudienceAsync(draft.Segment, ct);
        var keyboard = new InlineKeyboardMarkup()
            .AddButton($"📣 Отправить {audience.Reachable} чел.", $"{Prefix}:rc:{draft.Id:N}")
            .AddNewRow()
            .AddButton("✏️ Изменить текст", $"{Prefix}:rt:{draft.Id:N}")
            .AddButton("✖ Отмена", $"{Prefix}:rx:{draft.Id:N}");
        await bot.SendMessage(chatId, $"☝️ Так увидят напоминание. Отправить {audience.Reachable} людям?",
            replyMarkup: keyboard, cancellationToken: ct);
    }

    private async Task HandleSegmentAsync(CallbackContext context, string action, Segment segment, CancellationToken ct)
    {
        var chatId = context.ChatId;
        switch (action)
        {
            case "seg":
                await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
                var rows = await segments.GetRowsAsync(segment, ct);
                await EditAsync(context.Message, RenderList(segment, rows), ListKeyboard(segment), ct);
                break;

            case "dl":
                await bot.AnswerCallbackQuery(context.Query.Id, "Готовлю файл…", cancellationToken: ct);
                await bot.SendChatAction(chatId, ChatAction.UploadDocument, cancellationToken: ct);
                await using (var stream = new MemoryStream(await reports.CustomersExcelAsync(segment, ct)))
                    await bot.SendDocument(chatId,
                        InputFile.FromStream(stream, $"payonce-{segment.ToString().ToLowerInvariant()}-{time.GetUtcNow():yyyy-MM-dd}.xlsx"),
                        caption: $"📥 {SegmentService.Title(segment)}", cancellationToken: ct);
                break;

            case "rem":
                await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
                await SendDraftAsync(chatId, await reminders.CreateDraftAsync(chatId, segment, ct), ct);
                break;
        }
    }

    private async Task HandleDraftAsync(CallbackContext context, string action, Guid draftId, CancellationToken ct)
    {
        var chatId = context.ChatId;

        if (action == "rc")
        {
            var (result, count) = await reminders.ConfirmAsync(draftId, chatId, ct);
            await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
            var text = result switch
            {
                ConfirmResult.Queued => $"📣 Рассылка запущена: {count} сообщ. Отправка идёт не быстрее {reminderOptions.Value.MessagesPerSecond} в секунду, заблокировавших бота отметим автоматически.",
                ConfirmResult.AlreadySent => $"Эта рассылка уже отправлена ({count} получателей). Повторно не отправляю.",
                ConfirmResult.NobodyToSend => "Сейчас некому отправлять: все в сегменте недоступны или недавно получали напоминание.",
                _ => "Черновик не найден. Начните заново из «👥 Покупатели».",
            };
            await EditAsync(context.Message, text, null, ct);
            return;
        }

        var draft = await reminders.FindDraftAsync(draftId, chatId, ct);
        if (draft is null)
        {
            await bot.AnswerCallbackQuery(context.Query.Id, "Черновик уже отправлен или отменён", cancellationToken: ct);
            return;
        }

        await bot.AnswerCallbackQuery(context.Query.Id, cancellationToken: ct);
        switch (action)
        {
            case "rp":
                await SendPreviewAsync(chatId, draft, ct);
                break;
            case "rt":
                await reminders.AwaitTextAsync(draft, ct);
                await EditAsync(context.Message, "✏️ Пришлите текст напоминания одним сообщением.\nОтмена — /cancel", null, ct);
                break;
            case "rx":
                await reminders.CancelAsync(draft.Id, chatId, ct);
                await EditAsync(context.Message, "Рассылка отменена.", null, ct);
                break;
        }
    }

    private async Task SendDraftAsync(long chatId, ReminderDraft draft, CancellationToken ct)
    {
        var audience = await reminders.AudienceAsync(draft.Segment, ct);
        var text =
            $"📣 <b>Напоминание: {BotUi.Html(SegmentService.Title(draft.Segment))}</b>\n\n" +
            $"Получат: <b>{audience.Reachable}</b> из {audience.Total}. Не получат демо-записи, заблокировавшие бота, " +
            $"отписавшиеся и те, кому уже писали за последние {reminderOptions.Value.CooldownDays} дн.\n\n" +
            $"Текст:\n<blockquote>{BotUi.Html(draft.Text)}</blockquote>";

        var keyboard = new InlineKeyboardMarkup();
        if (audience.Reachable > 0)
            keyboard.AddButton("👁 Посмотреть, как увидят", $"{Prefix}:rp:{draft.Id:N}").AddNewRow();
        keyboard.AddButton("✏️ Свой текст", $"{Prefix}:rt:{draft.Id:N}")
            .AddButton("✖ Отмена", $"{Prefix}:rx:{draft.Id:N}");

        await bot.SendMessage(chatId, text, ParseMode.Html, replyMarkup: keyboard, cancellationToken: ct);
    }

    private async Task<string> RenderSegmentsAsync(CancellationToken ct)
    {
        var rows = await segments.GetRowsAsync(null, ct);
        var sb = new StringBuilder();
        sb.AppendLine("👥 <b>Покупатели по этапам</b>");
        sb.AppendLine("<i>каждый человек — в одном сегменте: там, где остановился</i>").AppendLine();
        foreach (var segment in SegmentService.All)
        {
            var inSegment = rows.Where(r => r.Segment == segment).ToList();
            var real = inSegment.Count(r => !r.IsDemo);
            sb.AppendLine($"{BotUi.Html(SegmentService.Title(segment))} — <b>{inSegment.Count}</b>" + (real > 0 ? $" (живых: {real})" : ""));
        }
        sb.AppendLine().AppendLine("Выберите сегмент: список, выгрузка в Excel и напоминание.");
        return sb.ToString();
    }

    private string RenderList(Segment segment, IReadOnlyList<CustomerRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<b>{BotUi.Html(SegmentService.Title(segment))}</b> — {rows.Count} чел.").AppendLine();
        foreach (var r in rows.Take(ListLimit))
        {
            var who = r.Username is not null
                ? $"<a href=\"https://t.me/{BotUi.Html(r.Username)}\">{BotUi.Html(r.FirstName ?? r.Username)}</a> @{BotUi.Html(r.Username)}"
                : BotUi.Html(r.FirstName ?? "Без имени");
            var details = new List<string>();
            if (r.FailureReason is not null) details.Add(r.FailureReason);
            if (segment is Segment.Expired or Segment.Active && r.AccessUntil is { } until) details.Add($"доступ до {until:dd.MM}");
            if (segment == Segment.Active) details.Add($"модуль {r.ModulesUnlocked}/{product.Value.Modules.Count}");
            if (r.BlockedAt is not null) details.Add("🚫 заблокировал бота");
            if (r.RemindersOptOut) details.Add("🔕 отписан");
            if (r.IsDemo) details.Add("демо");

            sb.AppendLine($"• {who} · <code>{r.ChatId}</code>" + (details.Count > 0 ? $" — {BotUi.Html(string.Join(", ", details))}" : ""));
        }
        if (rows.Count > ListLimit)
            sb.AppendLine().AppendLine($"…и ещё {rows.Count - ListLimit}. Полный список — в файле.");
        if (rows.Count == 0)
            sb.AppendLine("Пока никого.");
        sb.AppendLine().AppendLine("<i>chat id копируется нажатием.</i>");
        return sb.ToString();
    }

    private static InlineKeyboardMarkup SegmentsKeyboard()
    {
        var keyboard = new InlineKeyboardMarkup();
        foreach (var segment in SegmentService.All)
            keyboard.AddNewRow().AddButton(SegmentService.Title(segment), $"{Prefix}:seg:{(int)segment}");
        return keyboard.AddNewRow().AddButton("← Назад к сводке", SalesPanel.Data(SellerView.Summary, 30));
    }

    private static InlineKeyboardMarkup ListKeyboard(Segment segment)
    {
        var keyboard = new InlineKeyboardMarkup().AddButton("📥 Скачать список", $"{Prefix}:dl:{(int)segment}");
        if (SegmentService.CanRemind(segment))
            keyboard.AddButton("📣 Напомнить", $"{Prefix}:rem:{(int)segment}");
        return keyboard.AddNewRow().AddButton("← Сегменты", OpenCallback);
    }

    private async Task EditAsync(Message message, string text, InlineKeyboardMarkup? keyboard, CancellationToken ct)
    {
        try
        {
            await bot.EditMessageText(message.Chat.Id, message.Id, text, ParseMode.Html,
                replyMarkup: keyboard, linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: ct);
        }
        catch (ApiRequestException ex) when (ex.Message.Contains("message is not modified"))
        {
        }
    }
}

/// <summary>Takes the seller's own reminder text after "Write my own text".</summary>
public sealed class ReminderTextInput(ITelegramBotClient bot, ReminderService reminders, CustomersPanel panel) : ITextInputHandler
{
    public bool OwnerOnly => true;

    public async Task<bool> TryHandleAsync(MessageContext context, CancellationToken ct)
    {
        var draft = await reminders.FindAwaitingTextAsync(context.ChatId, ct);
        if (draft is null)
            return false;

        if (context.Command == "/cancel")
        {
            await reminders.CancelAsync(draft.Id, context.ChatId, ct);
            await bot.SendMessage(context.ChatId, "Рассылка отменена.", cancellationToken: ct);
            return true;
        }

        await reminders.SetTextAsync(draft, context.Text, ct);
        await panel.SendPreviewAsync(context.ChatId, draft, ct);
        return true;
    }
}
