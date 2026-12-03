using PayOnce.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Delivery;

namespace PayOnce.Payments;

public enum NotificationOutcome
{
    Applied,
    Duplicate,
    UnknownOrder,
    AmountMismatch,
}

public sealed class PaymentNotificationHandler(
    AppDbContext db, IOptions<ProductOptions> product, TimeProvider time, ILogger<PaymentNotificationHandler> logger)
{
    public async Task<NotificationOutcome> HandleAsync(PaymentNotificationDto notification, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == notification.OrderId, ct);

        if (order is null)
        {
            logger.LogWarning("Notification {EventId} refers to unknown order {OrderId}",
                notification.EventId, notification.OrderId);
            return NotificationOutcome.UnknownOrder;
        }

        if (order.AmountKopecks != notification.AmountKopecks)
        {
            logger.LogError(
                "Notification {EventId}: amount {Amount} does not match order {OrderId} amount {Expected}",
                notification.EventId, notification.AmountKopecks, order.Id, order.AmountKopecks);
            return NotificationOutcome.AmountMismatch;
        }

        var now = time.GetUtcNow().UtcDateTime;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The first write of the transaction claims the event id. If a copy of this event was
        // already applied, or is being applied right now in a parallel request, the unique index
        // rejects this one. Checking "does it exist?" first would not be enough: two parallel
        // requests could both see "no" and both apply the payment.
        db.PaymentNotifications.Add(new PaymentNotification
        {
            EventId = notification.EventId,
            OrderId = notification.OrderId,
            Result = notification.Status == PaymentNotificationDto.Succeeded
                ? PaymentResult.Succeeded
                : PaymentResult.Failed,
            FailureReason = notification.FailureReason,
            AmountKopecks = notification.AmountKopecks,
            ReceivedAt = now,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            db.DuplicateNotifications.Add(new DuplicateNotification { EventId = notification.EventId, ReceivedAt = now });
            await db.SaveChangesAsync(ct);

            logger.LogInformation("Duplicate notification {EventId} ignored", notification.EventId);
            return NotificationOutcome.Duplicate;
        }

        var tracked = await db.Orders.SingleAsync(o => o.Id == notification.OrderId, ct);
        var customer = await db.Customers.FindAsync([tracked.ChatId], ct);
        Apply(tracked, customer, notification, now);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        logger.LogInformation("Notification {EventId} applied: order {OrderId} is {Status}",
            notification.EventId, tracked.Id, tracked.Status);
        return NotificationOutcome.Applied;
    }

    private void Apply(Order order, Customer? customer, PaymentNotificationDto notification, DateTime now)
    {
        // A paid order is final: a second success (another event id) must not deliver the product
        // twice, and a late failure must not cancel a payment that went through.
        if (order.Status == OrderStatus.Paid)
        {
            logger.LogInformation("Order {OrderId} is already paid, notification {EventId} changes nothing",
                order.Id, notification.EventId);
            return;
        }

        order.Version++;

        if (notification.Status == PaymentNotificationDto.Succeeded)
        {
            order.Status = OrderStatus.Paid;
            order.PaidAt = now;
            var renewal = customer?.ModulesUnlocked > 0;
            if (customer is not null)
                GrantAccess(customer, now);
            db.FunnelEvents.Add(new FunnelEvent { ChatId = order.ChatId, Step = FunnelStep.Paid, At = now });
            db.Outbox.Add(NewOutboxMessage(OutboxType.DeliverProduct, order,
                renewal ? OutboxProcessor.RenewalPayload : null, now));
        }
        else
        {
            order.Status = OrderStatus.Failed;
            order.FailedAttempts++;
            order.LastFailureReason = notification.FailureReason;
            db.Outbox.Add(NewOutboxMessage(OutboxType.NotifyPaymentFailed, order, notification.FailureReason, now));
        }
    }

    // A renewal extends from the current end date if access is still running, so paid days are never lost.
    private void GrantAccess(Customer customer, DateTime now)
    {
        var days = product.Value.AccessDays;
        customer.AccessUntil = days > 0
            ? (customer.AccessUntil is { } until && until > now ? until : now).AddDays(days)
            : null;
        customer.ModulesUnlocked = Math.Max(1, customer.ModulesUnlocked);
    }

    private static OutboxMessage NewOutboxMessage(OutboxType type, Order order, string? payload, DateTime now) => new()
    {
        Type = type,
        OrderId = order.Id,
        ChatId = order.ChatId,
        Payload = payload,
        CreatedAt = now,
        NextAttemptAt = now,
    };
}
