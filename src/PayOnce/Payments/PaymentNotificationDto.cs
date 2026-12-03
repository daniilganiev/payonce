namespace PayOnce.Payments;

public sealed record PaymentNotificationDto(
    string EventId,
    Guid OrderId,
    string Status,
    long AmountKopecks,
    string? FailureReason)
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public bool IsWellFormed =>
        !string.IsNullOrWhiteSpace(EventId) && EventId.Length <= 100 &&
        OrderId != Guid.Empty &&
        AmountKopecks > 0 &&
        (Status == Succeeded || (Status == Failed && !string.IsNullOrWhiteSpace(FailureReason)));
}

public static class FailureReasons
{
    public const string InsufficientFunds = "insufficient_funds";
    public const string CardDeclined = "card_declined";

    public static string Describe(string? code) => code switch
    {
        InsufficientFunds => "недостаточно средств",
        CardDeclined => "банк отклонил платёж",
        null or "" => "причина не указана",
        _ => code,
    };
}
