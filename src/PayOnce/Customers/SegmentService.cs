using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Data;
using PayOnce.Payments;

namespace PayOnce.Customers;

public sealed record CustomerRow(
    long ChatId,
    string? FirstName,
    string? Username,
    Segment Segment,
    string? FailureReason,
    DateTime? AccessUntil,
    int ModulesUnlocked,
    bool IsDemo,
    DateTime? BlockedAt,
    bool RemindersOptOut,
    DateTime? LastReminderAt,
    DateTime CreatedAt)
{
    public string DisplayName => string.Join(" ", new[] { FirstName, Username is null ? null : "@" + Username }.Where(x => x is not null));
}

/// <summary>Puts every person who opened the bot into exactly one segment: the place they stopped.</summary>
public sealed class SegmentService(AppDbContext db, IOptions<ReminderOptions> reminders, TimeProvider time)
{
    public static readonly Segment[] All = [Segment.JustLooked, Segment.NotPaid, Segment.PaymentFailed, Segment.Expired, Segment.Active];

    public static string Title(Segment segment) => segment switch
    {
        Segment.JustLooked => "👀 Посмотрели и ушли",
        Segment.NotPaid => "🛒 Не дошли до оплаты",
        Segment.PaymentFailed => "❌ Оплата не прошла",
        Segment.Expired => "⏳ Не продлили доступ",
        _ => "✅ Покупатели с доступом",
    };

    public static bool CanRemind(Segment segment) => segment != Segment.Active;

    public async Task<IReadOnlyList<CustomerRow>> GetRowsAsync(Segment? only, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;

        var raw = await db.Customers.AsNoTracking()
            .Select(c => new
            {
                Customer = c,
                HasPaid = db.Orders.Any(o => o.ChatId == c.ChatId && o.Status == OrderStatus.Paid),
                LastFailure = db.Orders
                    .Where(o => o.ChatId == c.ChatId && o.Status == OrderStatus.Failed)
                    .OrderByDescending(o => o.CreatedAt)
                    .Select(o => o.LastFailureReason)
                    .FirstOrDefault(),
                HasFailed = db.Orders.Any(o => o.ChatId == c.ChatId && o.Status == OrderStatus.Failed),
                ClickedBuy = db.FunnelEvents.Any(e => e.ChatId == c.ChatId && e.Step == FunnelStep.ClickedBuy),
            })
            .ToListAsync(ct);

        var rows = raw.Select(x =>
        {
            var c = x.Customer;
            var segment =
                x.HasPaid ? (c.AccessUntil is { } until && until <= now ? Segment.Expired : Segment.Active)
                : x.HasFailed ? Segment.PaymentFailed
                : x.ClickedBuy ? Segment.NotPaid
                : Segment.JustLooked;

            return new CustomerRow(c.ChatId, c.FirstName, c.Username, segment,
                segment == Segment.PaymentFailed ? FailureReasons.Describe(x.LastFailure) : null,
                c.AccessUntil, c.ModulesUnlocked, c.IsDemo, c.BlockedAt, c.RemindersOptOut, c.LastReminderAt, c.CreatedAt);
        });

        return rows
            .Where(r => only is null || r.Segment == only)
            .OrderByDescending(r => r.IsDemo ? 0 : 1)
            .ThenByDescending(r => r.CreatedAt)
            .ToList();
    }

    /// <summary>Who may receive a reminder now: real people who did not block the bot, did not opt out and were not reminded recently.</summary>
    public bool IsReachable(CustomerRow row) =>
        !row.IsDemo && row.BlockedAt is null && !row.RemindersOptOut &&
        (row.LastReminderAt is null || row.LastReminderAt <= time.GetUtcNow().UtcDateTime.AddDays(-reminders.Value.CooldownDays));
}
