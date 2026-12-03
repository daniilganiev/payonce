namespace PayOnce.Data;

public class Customer
{
    public long ChatId { get; set; }
    public string? FirstName { get; set; }
    public string? Username { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Generated demo history: shown in lists, never messaged.</summary>
    public bool IsDemo { get; set; }

    /// <summary>Set when Telegram answers 403: the person blocked the bot, so nothing is sent to them.</summary>
    public DateTime? BlockedAt { get; set; }

    public bool RemindersOptOut { get; set; }
    public DateTime? LastReminderAt { get; set; }

    /// <summary>End of paid access; null with a paid order means access without a time limit.</summary>
    public DateTime? AccessUntil { get; set; }

    public int ModulesUnlocked { get; set; }
}

public enum FunnelStep
{
    Started = 1,
    ClickedBuy = 2,
    PaymentAttempted = 3,
    Paid = 4,
}

public class FunnelEvent
{
    public long Id { get; set; }
    public long ChatId { get; set; }
    public FunnelStep Step { get; set; }
    public DateTime At { get; set; }
}

public enum OrderStatus
{
    Pending = 0,
    Paid = 1,
    Failed = 2,
}

public class Order
{
    public Guid Id { get; set; }
    public long ChatId { get; set; }

    // Money is stored in kopecks as an integer: no floating-point rounding, and SQLite can aggregate it.
    public long AmountKopecks { get; set; }

    public OrderStatus Status { get; set; }
    public int FailedAttempts { get; set; }
    public string? LastFailureReason { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PaidAt { get; set; }

    // Optimistic concurrency token: two parallel updates of one order cannot both win.
    public int Version { get; set; }
}

public enum PaymentResult
{
    Succeeded = 1,
    Failed = 2,
}

/// <summary>Inbox of accepted payment notifications. EventId is unique: a notification is applied exactly once.</summary>
public class PaymentNotification
{
    public long Id { get; set; }
    public required string EventId { get; set; }
    public Guid OrderId { get; set; }
    public PaymentResult Result { get; set; }
    public string? FailureReason { get; set; }
    public long AmountKopecks { get; set; }
    public DateTime ReceivedAt { get; set; }
}

/// <summary>Notifications rejected as repeats of an already applied event (kept for monitoring).</summary>
public class DuplicateNotification
{
    public long Id { get; set; }
    public required string EventId { get; set; }
    public DateTime ReceivedAt { get; set; }
}

public enum OutboxType
{
    DeliverProduct = 1,
    NotifyPaymentFailed = 2,
    SendReminder = 3,
}

public enum Segment
{
    JustLooked = 1,
    NotPaid = 2,
    PaymentFailed = 3,
    Expired = 4,
    Active = 5,
}

/// <summary>
/// A reminder the seller is preparing. Confirming creates the broadcast with the same id,
/// and the id is the primary key there: a second press of "Send" cannot send it twice.
/// </summary>
public class ReminderDraft
{
    public Guid Id { get; set; }
    public long OwnerChatId { get; set; }
    public Segment Segment { get; set; }
    public required string Text { get; set; }
    public bool AwaitingText { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Small key-value facts the app keeps between restarts (for example, Telegram file ids).</summary>
public class AppState
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}

public class Broadcast
{
    public Guid Id { get; set; }
    public Segment Segment { get; set; }
    public required string Text { get; set; }
    public int Recipients { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Transactional outbox: a side effect (a message to the buyer) is written in the same transaction
/// as the payment, and a background worker performs it, retrying until it succeeds.
/// </summary>
public class OutboxMessage
{
    public long Id { get; set; }
    public OutboxType Type { get; set; }
    public Guid OrderId { get; set; }
    public long ChatId { get; set; }
    public string? Payload { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public DateTime? DeadAt { get; set; }
}
