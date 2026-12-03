using PayOnce.Data;
using PayOnce.Payments;
using Microsoft.EntityFrameworkCore;

namespace PayOnce.Analytics;

public sealed record FunnelStage(FunnelStep Step, string Title, int Users, double? ConversionFromPrevious);

public sealed record DailyRevenue(DateOnly Day, long RevenueKopecks, int Payments);

public sealed record FailureReasonStat(string Code, string Title, int Count);

public sealed record AnalyticsSummary(
    int Days,
    DateTime From,
    DateTime To,
    long RevenueKopecks,
    int Payments,
    long RecoveredRevenueKopecks,
    int RecoveredPayments,
    double? PaymentSuccessRate,
    int DuplicatesBlocked,
    IReadOnlyList<FunnelStage> Funnel,
    IReadOnlyList<DailyRevenue> RevenueByDay,
    IReadOnlyList<FailureReasonStat> FailureReasons);

public sealed record FunnelLeak(FunnelStage From, FunnelStage To)
{
    public int LostUsers => From.Users - To.Users;
}

public static class AnalyticsSummaryExtensions
{
    /// <summary>The funnel transition that loses the most people.</summary>
    public static FunnelLeak? BiggestLeak(this AnalyticsSummary summary) =>
        summary.Funnel.Zip(summary.Funnel.Skip(1))
            .Where(p => p.First.Users > 0)
            .Select(p => new FunnelLeak(p.First, p.Second))
            .MaxBy(l => l.LostUsers);
}

public sealed class AnalyticsService(AppDbContext db, TimeProvider time)
{
    private static readonly (FunnelStep Step, string Title)[] FunnelSteps =
    [
        (FunnelStep.Started, "Открыли бота"),
        (FunnelStep.ClickedBuy, "Нажали «Купить»"),
        (FunnelStep.PaymentAttempted, "Попытались оплатить"),
        (FunnelStep.Paid, "Оплатили"),
    ];

    public async Task<AnalyticsSummary> GetSummaryAsync(int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 365);
        var to = time.GetUtcNow().UtcDateTime;
        var from = to.Date.AddDays(-(days - 1));

        // Each stage counts distinct people, not clicks: one person pressing "Buy" five times is one buyer.
        var usersByStep = await db.FunnelEvents
            .Where(e => e.At >= from && e.At <= to)
            .GroupBy(e => e.Step)
            .Select(g => new { Step = g.Key, Users = g.Select(e => e.ChatId).Distinct().Count() })
            .ToDictionaryAsync(x => x.Step, x => x.Users, ct);

        var funnel = new List<FunnelStage>();
        int? previous = null;
        foreach (var (step, title) in FunnelSteps)
        {
            var users = usersByStep.GetValueOrDefault(step);
            funnel.Add(new FunnelStage(step, title, users, previous is > 0 ? (double)users / previous.Value : null));
            previous = users;
        }

        var paidOrders = db.Orders.Where(o => o.Status == OrderStatus.Paid && o.PaidAt >= from && o.PaidAt <= to);

        var revenue = await paidOrders.SumAsync(o => o.AmountKopecks, ct);
        var payments = await paidOrders.CountAsync(ct);

        // Recovered revenue: orders paid after at least one failed attempt, i.e. buyers the bot
        // brought back with its "try another card" offer.
        var recovered = paidOrders.Where(o => o.FailedAttempts > 0);
        var recoveredRevenue = await recovered.SumAsync(o => o.AmountKopecks, ct);
        var recoveredPayments = await recovered.CountAsync(ct);

        var dailyRows = await paidOrders
            .GroupBy(o => o.PaidAt!.Value.Date)
            .Select(g => new { Day = g.Key, Revenue = g.Sum(o => o.AmountKopecks), Payments = g.Count() })
            .ToListAsync(ct);
        var daily = dailyRows.ToDictionary(r => DateOnly.FromDateTime(r.Day));
        var revenueByDay = Enumerable.Range(0, days)
            .Select(i => DateOnly.FromDateTime(from.AddDays(i)))
            .Select(d => daily.TryGetValue(d, out var r)
                ? new DailyRevenue(d, r.Revenue, r.Payments)
                : new DailyRevenue(d, 0, 0))
            .ToList();

        var notifications = db.PaymentNotifications.Where(n => n.ReceivedAt >= from && n.ReceivedAt <= to);
        var succeeded = await notifications.CountAsync(n => n.Result == PaymentResult.Succeeded, ct);
        var failed = await notifications.CountAsync(n => n.Result == PaymentResult.Failed, ct);

        var failureReasons = (await notifications
                .Where(n => n.Result == PaymentResult.Failed)
                .GroupBy(n => n.FailureReason)
                .Select(g => new { Code = g.Key, Count = g.Count() })
                .ToListAsync(ct))
            .OrderByDescending(r => r.Count)
            .Select(r => new FailureReasonStat(r.Code ?? "", FailureReasons.Describe(r.Code), r.Count))
            .ToList();

        var duplicates = await db.DuplicateNotifications.CountAsync(d => d.ReceivedAt >= from && d.ReceivedAt <= to, ct);

        return new AnalyticsSummary(
            days, from, to, revenue, payments, recoveredRevenue, recoveredPayments,
            succeeded + failed > 0 ? (double)succeeded / (succeeded + failed) : null,
            duplicates, funnel, revenueByDay, failureReasons);
    }
}
