using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace PayOnce.Analytics;

/// <summary>
/// Asks an LLM where the funnel loses money. Only aggregated numbers are sent: no names,
/// usernames or chat ids of buyers ever leave the service.
/// </summary>
public sealed class AiInsightsService(
    IOptions<ProductOptions> product, ILogger<AiInsightsService> logger, IChatClient? chatClient = null)
{
    private const string SystemPrompt =
        """
        Ты аналитик продаж цифровых продуктов (курсы, гайды и т. п.).
        Продукт продаётся внутри Telegram-бота: человек открывает бота и видит карточку продукта с ценой,
        нажимает «Купить», выбирает карту и платит. Форм, полей и сайта нет. Если оплата не прошла,
        бот сам предлагает попробовать ещё раз.
        На входе сводные метрики за период. Шаг с самой большой потерей людей уже посчитан в поле weakestStep,
        опирайся на него и не пересчитывай.
        recoveredRevenueRub — продажи, спасённые после отказа: люди, оплатившие со второй попытки. Конверсия шага — доля людей, перешедших с предыдущего шага.
        Начни с одной фразы: где теряется больше всего людей и сколько это в деньгах по цене продукта.
        Затем дай 3–4 конкретные рекомендации владельцу для этого бота.
        Цифры бери только из данных. Отвечай на русском, коротко, нумерованным списком, без Markdown.
        """;

    public bool IsConfigured => chatClient is not null;

    public async Task<string> AnalyzeAsync(AnalyticsSummary summary, CancellationToken ct)
    {
        var priceKopecks = product.Value.PriceKopecks;

        if (chatClient is null)
            return "AI-разбор не настроен: задайте ключ Ai:ApiKey (см. README).";

        var leak = summary.BiggestLeak();

        var metrics = new
        {
            periodDays = summary.Days,
            productPriceRub = priceKopecks / 100m,
            weakestStep = leak is null ? null : new
            {
                from = leak.From.Title,
                to = leak.To.Title,
                lostUsers = leak.LostUsers,
                conversionPercent = Math.Round((double)leak.To.Users / leak.From.Users * 100, 1),
            },
            revenueRub = summary.RevenueKopecks / 100m,
            payments = summary.Payments,
            funnel = summary.Funnel.Select(s => new
            {
                step = s.Title,
                users = s.Users,
                conversionFromPreviousPercent = s.ConversionFromPrevious is { } c ? Math.Round(c * 100, 1) : (double?)null,
            }),
            paymentSuccessRatePercent = summary.PaymentSuccessRate is { } r ? Math.Round(r * 100, 1) : (double?)null,
            failureReasons = summary.FailureReasons.Select(f => new { reason = f.Title, count = f.Count }),
            recoveredRevenueRub = summary.RecoveredRevenueKopecks / 100m,
            recoveredPayments = summary.RecoveredPayments,
        };

        ChatMessage[] messages =
        [
            new(ChatRole.System, SystemPrompt),
            new(ChatRole.User, JsonSerializer.Serialize(metrics, JsonSerializerOptions.Web)),
        ];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            var response = await chatClient.GetResponseAsync(
                messages, new ChatOptions { Temperature = 0.3f, MaxOutputTokens = 1200 }, timeout.Token);
            return string.IsNullOrWhiteSpace(response.Text) ? "Модель вернула пустой ответ, попробуйте ещё раз." : response.Text.Trim();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "AI insights request failed");
            return "AI сейчас недоступен, попробуйте позже.";
        }
    }
}
