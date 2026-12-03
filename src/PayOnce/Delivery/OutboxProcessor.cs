using PayOnce.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace PayOnce.Delivery;

public interface ICustomerNotifier
{
    Task SendAccessAsync(long chatId, bool renewal, CancellationToken ct);
    Task SendPaymentFailedAsync(long chatId, Guid orderId, string? reason, CancellationToken ct);
    Task SendReminderAsync(long chatId, string text, Segment segment, CancellationToken ct);
}

/// <summary>The recipient blocked the bot: retrying will never help.</summary>
public sealed class RecipientBlockedException(long chatId) : Exception($"Chat {chatId} blocked the bot");

/// <summary>Telegram asked to slow down (429) and said for how long.</summary>
public sealed class RetryLaterException(TimeSpan delay) : Exception($"Rate limited, retry after {delay}")
{
    public TimeSpan Delay { get; } = delay;
}

/// <summary>
/// Performs side effects recorded in the outbox. Delivery is at-least-once: if the process dies
/// after sending but before saving, the message is sent again. That is the right trade-off here —
/// a repeated chat message is harmless, lost access to a paid product is not.
/// </summary>
public sealed class OutboxProcessor(
    AppDbContext db, ICustomerNotifier notifier, TimeProvider time, ILogger<OutboxProcessor> logger)
{
    public const int BatchSize = 20;
    public const int MaxAttempts = 8;

    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;

        var due = await db.Outbox
            .Where(m => m.ProcessedAt == null && m.DeadAt == null && m.NextAttemptAt <= now)
            .OrderBy(m => m.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var message in due)
        {
            try
            {
                await SendAsync(message, ct);
                message.ProcessedAt = time.GetUtcNow().UtcDateTime;
            }
            catch (RecipientBlockedException)
            {
                // Not a failure to retry: remember the block and stop sending to this person.
                message.ProcessedAt = now;
                message.LastError = "blocked by recipient";
                await db.Customers.Where(c => c.ChatId == message.ChatId)
                    .ExecuteUpdateAsync(c => c.SetProperty(x => x.BlockedAt, now), ct);
                logger.LogInformation("Chat {ChatId} blocked the bot, marked and skipped", message.ChatId);
            }
            catch (RetryLaterException ex)
            {
                // Telegram's own instruction: wait exactly that long; it is not counted as a failed attempt.
                message.NextAttemptAt = now + ex.Delay;
                logger.LogWarning("Telegram rate limit hit, outbox message {Id} waits {Delay}", message.Id, ex.Delay);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.Attempts++;
                message.LastError = ex.Message;

                if (message.Attempts >= MaxAttempts)
                {
                    message.DeadAt = now;
                    logger.LogError(ex, "Outbox message {Id} gave up after {Attempts} attempts", message.Id, message.Attempts);
                }
                else
                {
                    message.NextAttemptAt = now + Backoff(message.Attempts);
                    logger.LogWarning(ex, "Outbox message {Id} failed, retry at {NextAttemptAt}", message.Id, message.NextAttemptAt);
                }
            }

            await db.SaveChangesAsync(ct);
        }

        return due.Count;
    }

    public static TimeSpan Backoff(int attempts) => TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, attempts)));

    private async Task SendAsync(OutboxMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case OutboxType.DeliverProduct:
                await notifier.SendAccessAsync(message.ChatId, message.Payload == RenewalPayload, ct);
                break;
            case OutboxType.NotifyPaymentFailed:
                await notifier.SendPaymentFailedAsync(message.ChatId, message.OrderId, message.Payload, ct);
                break;
            case OutboxType.SendReminder:
                var broadcastId = Guid.ParseExact(message.Payload!, "N");
                var broadcast = await db.Broadcasts.AsNoTracking().SingleAsync(b => b.Id == broadcastId, ct);
                await notifier.SendReminderAsync(message.ChatId, broadcast.Text, broadcast.Segment, ct);
                break;
            default:
                throw new InvalidOperationException($"Unknown outbox message type {message.Type}");
        }
    }

    public const string RenewalPayload = "renewal";
}

public sealed class OutboxWorker(
    IServiceScopeFactory scopeFactory, IOptions<WorkerOptions> options, ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // In OnRequest mode the outbox is drained inside requests and by the timer call instead.
        if (!options.Value.OutboxEnabled || options.Value.Mode == WorkMode.OnRequest)
            return;

        using var timer = new PeriodicTimer(options.Value.OutboxInterval);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<OutboxProcessor>();
                while (await processor.ProcessDueAsync(stoppingToken) == OutboxProcessor.BatchSize)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Outbox processing failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Used when no bot token is configured: the service still runs, messages go to the log.</summary>
public sealed class LoggingNotifier(ILogger<LoggingNotifier> logger) : ICustomerNotifier
{
    public Task SendAccessAsync(long chatId, bool renewal, CancellationToken ct)
    {
        logger.LogInformation("[no bot] Product access would be sent to chat {ChatId}", chatId);
        return Task.CompletedTask;
    }

    public Task SendReminderAsync(long chatId, string text, Segment segment, CancellationToken ct)
    {
        logger.LogInformation("[no bot] Reminder would be sent to chat {ChatId}", chatId);
        return Task.CompletedTask;
    }

    public Task SendPaymentFailedAsync(long chatId, Guid orderId, string? reason, CancellationToken ct)
    {
        logger.LogInformation("[no bot] Payment failure ({Reason}) would be reported to chat {ChatId}", reason, chatId);
        return Task.CompletedTask;
    }
}
