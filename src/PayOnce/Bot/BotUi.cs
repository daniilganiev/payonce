using System.Globalization;
using System.Net;
using System.Text;
using PayOnce.Data;
using PayOnce.Payments;
using Telegram.Bot.Types.ReplyMarkups;

namespace PayOnce.Bot;

public static class BotUi
{
    public const string BuyCallback = "buy";
    public const string BuyAgainCallback = "buy_again";
    public const string MyMaterialsCallback = "my";
    public const string OptOutCallback = "optout";
    public const string ModulePrefix = "mod";
    private const string PayPrefix = "pay";

    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public static string Rub(long kopecks) => (kopecks / 100m).ToString("#,0.##", Ru) + " ₽";

    public static string Html(string text) => WebUtility.HtmlEncode(text);

    public static InlineKeyboardMarkup BuyButton(long priceKopecks, bool testMode) =>
        new InlineKeyboardMarkup().AddButton($"🛒 Купить за {Rub(priceKopecks)}" + (testMode ? " (тест)" : ""), BuyCallback);

    public static InlineKeyboardMarkup PaymentOutcomes(Guid orderId) => new InlineKeyboardMarkup()
        .AddButton("✅ Оплата пройдёт", PayData(orderId, TestCard.Success))
        .AddNewRow().AddButton("❌ Недостаточно средств", PayData(orderId, TestCard.InsufficientFunds))
        .AddNewRow().AddButton("❌ Банк отклонит", PayData(orderId, TestCard.Declined));

    public static InlineKeyboardMarkup AlreadyBought(bool testMode)
    {
        var keyboard = new InlineKeyboardMarkup().AddButton("📚 Мои материалы", MyMaterialsCallback);
        // Test mode only: lets testers walk through the purchase more than once.
        return testMode ? keyboard.AddNewRow().AddButton("🔄 Купить ещё раз (тест)", BuyAgainCallback) : keyboard;
    }

    /// <summary>Buyer's materials: open modules as links, the next one unlocks with "I finished module N".</summary>
    public static (string Text, InlineKeyboardMarkup Keyboard) Progress(
        ProductOptions product, int unlocked, DateTime? accessUntil, string? header = null, string? inviteUrl = null)
    {
        var modules = product.Modules;
        unlocked = Math.Clamp(unlocked, 1, modules.Count);

        var sb = new StringBuilder();
        if (header is not null)
            sb.AppendLine(header).AppendLine();
        sb.AppendLine($"📚 <b>{Html(product.Title)}</b>");
        if (accessUntil is { } until)
            sb.AppendLine($"Доступ до {until:dd.MM.yyyy}");
        sb.AppendLine();
        for (var i = 0; i < modules.Count; i++)
            sb.AppendLine((i < unlocked ? "✅ " : "🔒 ") + Html(modules[i].Title));
        if (unlocked < modules.Count)
            sb.AppendLine().AppendLine($"Следующий модуль откроется, когда пройдёте «{Html(modules[unlocked - 1].Title)}».");
        else
            sb.AppendLine().AppendLine("Все модули открыты 🎉");

        if (inviteUrl is null && !string.IsNullOrWhiteSpace(product.CommunityNote) && header is not null)
            sb.AppendLine().AppendLine($"💬 {Html(product.CommunityNote)}");

        var keyboard = new InlineKeyboardMarkup();
        for (var i = 0; i < unlocked; i++)
            keyboard.AddNewRow().AddButton(InlineKeyboardButton.WithUrl($"📖 {modules[i].Title}", modules[i].Url));
        if (unlocked < modules.Count)
            keyboard.AddNewRow().AddButton($"✅ Я прошёл модуль {unlocked}", $"{ModulePrefix}:{unlocked}");
        if (inviteUrl is not null)
            keyboard.AddNewRow().AddButton(InlineKeyboardButton.WithUrl("💬 Чат участников", inviteUrl));

        return (sb.ToString(), keyboard);
    }

    public static InlineKeyboardMarkup Reminder(Segment segment) => new InlineKeyboardMarkup()
        .AddButton(segment switch
        {
            Segment.PaymentFailed => "🔄 Попробовать ещё раз",
            Segment.Expired => "🔄 Продлить доступ",
            _ => "🛒 Купить",
        }, BuyCallback)
        .AddNewRow().AddButton("🔕 Не присылать напоминания", OptOutCallback);

    private static string PayData(Guid orderId, TestCard card) => $"{PayPrefix}:{orderId:N}:{(int)card}";

    public static bool TryParsePay(string data, out Guid orderId, out TestCard card)
    {
        orderId = default;
        card = default;
        var parts = data.Split(':');
        if (parts.Length != 3 || parts[0] != PayPrefix
            || !Guid.TryParseExact(parts[1], "N", out orderId)
            || !int.TryParse(parts[2], out var value) || !Enum.IsDefined((TestCard)value))
            return false;

        card = (TestCard)value;
        return true;
    }
}
