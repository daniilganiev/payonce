using PayOnce.Data;
using PayOnce.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace PayOnce.Analytics;

/// <summary>
/// Fills an empty database with 90 days of plausible sales history, so the dashboard
/// shows real-looking numbers right after the first start. Deterministic (fixed seed).
/// </summary>
public sealed class DemoDataSeeder(
    AppDbContext db, IOptions<ProductOptions> product, TimeProvider time, ILogger<DemoDataSeeder> logger)
{
    public const long FirstDemoChatId = 9_000_000_000;
    private const int Days = 90;
    private static readonly string[] DemoNames = ["Анна", "Илья", "Мария", "Дмитрий", "Ольга", "Кирилл", "Саша", "Ева", "Тимур", "Полина", "Глеб", "Вера"];

    public async Task SeedIfEmptyAsync(CancellationToken ct)
    {
        if (await db.Customers.AnyAsync(ct))
            return;

        var random = new Random(42);
        var now = time.GetUtcNow().UtcDateTime;
        var price = product.Value.PriceKopecks;
        var chatId = FirstDemoChatId;
        var eventNo = 0;

        for (var day = 0; day < Days; day++)
        {
            var date = now.Date.AddDays(day - Days + 1);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            var visitors = 10 + day / 6 + (weekend ? 6 : 0) + random.Next(0, 9);

            for (var v = 0; v < visitors; v++)
            {
                var at = date.AddHours(8).AddMinutes(random.Next(0, 15 * 60));
                if (at > now)
                    continue;

                var id = chatId++;
                var customer = new Customer { ChatId = id, FirstName = DemoNames[random.Next(DemoNames.Length)], Username = random.NextDouble() < 0.7 ? $"demo_user_{id - FirstDemoChatId}" : null, CreatedAt = at, IsDemo = true, BlockedAt = random.NextDouble() < 0.04 ? at : null, RemindersOptOut = random.NextDouble() < 0.03 };
                db.Customers.Add(customer);
                Track(id, FunnelStep.Started, at);

                if (random.NextDouble() > 0.42) continue;
                at = Later(at, random, now);
                Track(id, FunnelStep.ClickedBuy, at);

                if (random.NextDouble() > 0.78) continue;

                var order = new Order { Id = Guid.NewGuid(), ChatId = id, AmountKopecks = price, Status = OrderStatus.Pending, CreatedAt = at };
                db.Orders.Add(order);

                // First attempt, then the buyer may retry after a failure, as the bot suggests.
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    at = Later(at, random, now);
                    Track(id, FunnelStep.PaymentAttempted, at);

                    var success = random.NextDouble() < (attempt == 0 ? 0.84 : 0.72);
                    var reason = success ? null
                        : random.NextDouble() < 0.6 ? FailureReasons.InsufficientFunds : FailureReasons.CardDeclined;

                    var eventId = $"demo_{++eventNo}";
                    db.PaymentNotifications.Add(new PaymentNotification
                    {
                        EventId = eventId,
                        OrderId = order.Id,
                        Result = success ? PaymentResult.Succeeded : PaymentResult.Failed,
                        FailureReason = reason,
                        AmountKopecks = price,
                        ReceivedAt = at,
                    });
                    if (random.NextDouble() < 0.07)
                        db.DuplicateNotifications.Add(new DuplicateNotification { EventId = eventId, ReceivedAt = at });

                    if (success)
                    {
                        order.Status = OrderStatus.Paid;
                        order.PaidAt = at;
                        customer.AccessUntil = product.Value.AccessDays > 0 ? at.AddDays(product.Value.AccessDays) : null;
                        customer.ModulesUnlocked = random.Next(1, product.Value.Modules.Count + 1);
                        Track(id, FunnelStep.Paid, at);
                        break;
                    }

                    order.Status = OrderStatus.Failed;
                    order.FailedAttempts++;
                    order.LastFailureReason = reason;

                    if (random.NextDouble() > 0.45)
                        break;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation("Demo data seeded: {Customers} customers over {Days} days", chatId - FirstDemoChatId, Days);
    }

    private void Track(long chatId, FunnelStep step, DateTime at) =>
        db.FunnelEvents.Add(new FunnelEvent { ChatId = chatId, Step = step, At = at });

    private static DateTime Later(DateTime at, Random random, DateTime now)
    {
        var next = at.AddMinutes(random.Next(1, 12));
        return next > now ? now : next;
    }
}
