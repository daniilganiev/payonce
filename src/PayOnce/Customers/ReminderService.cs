using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Data;

namespace PayOnce.Customers;

public sealed record ReminderAudience(int Reachable, int Total);

public enum ConfirmResult
{
    Queued,
    AlreadySent,
    NotFound,
    NobodyToSend,
}

/// <summary>
/// Reminder flow: draft → (optional own text) → preview → confirm. Confirming queues one outbox
/// message per recipient; the outbox worker sends them within Telegram's rate limits.
/// </summary>
public sealed class ReminderService(
    AppDbContext db,
    SegmentService segments,
    IOptions<ReminderOptions> options,
    IOptions<ProductOptions> product,
    TimeProvider time,
    ILogger<ReminderService> logger)
{
    public const int MaxTextLength = 3000;

    public string DefaultText(Segment segment) =>
        (options.Value.Templates.GetValueOrDefault(segment.ToString()) ?? "Напоминаем о «{title}».")
        .Replace("{title}", product.Value.Title);

    public async Task<ReminderAudience> AudienceAsync(Segment segment, CancellationToken ct)
    {
        var rows = await segments.GetRowsAsync(segment, ct);
        return new ReminderAudience(rows.Count(segments.IsReachable), rows.Count);
    }

    public async Task<ReminderDraft> CreateDraftAsync(long ownerChatId, Segment segment, CancellationToken ct)
    {
        await db.ReminderDrafts.Where(d => d.OwnerChatId == ownerChatId).ExecuteDeleteAsync(ct);
        var draft = new ReminderDraft
        {
            Id = Guid.NewGuid(),
            OwnerChatId = ownerChatId,
            Segment = segment,
            Text = DefaultText(segment),
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        db.ReminderDrafts.Add(draft);
        await db.SaveChangesAsync(ct);
        return draft;
    }

    public Task<ReminderDraft?> FindDraftAsync(Guid id, long ownerChatId, CancellationToken ct) =>
        db.ReminderDrafts.FirstOrDefaultAsync(d => d.Id == id && d.OwnerChatId == ownerChatId, ct);

    public Task<ReminderDraft?> FindAwaitingTextAsync(long ownerChatId, CancellationToken ct) =>
        db.ReminderDrafts.FirstOrDefaultAsync(d => d.OwnerChatId == ownerChatId && d.AwaitingText, ct);

    public async Task AwaitTextAsync(ReminderDraft draft, CancellationToken ct)
    {
        draft.AwaitingText = true;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetTextAsync(ReminderDraft draft, string text, CancellationToken ct)
    {
        draft.Text = text.Trim().Length > MaxTextLength ? text.Trim()[..MaxTextLength] : text.Trim();
        draft.AwaitingText = false;
        await db.SaveChangesAsync(ct);
    }

    public async Task CancelAsync(Guid id, long ownerChatId, CancellationToken ct) =>
        await db.ReminderDrafts.Where(d => d.Id == id && d.OwnerChatId == ownerChatId).ExecuteDeleteAsync(ct);

    public async Task<(ConfirmResult Result, int Recipients)> ConfirmAsync(Guid draftId, long ownerChatId, CancellationToken ct)
    {
        var draft = await FindDraftAsync(draftId, ownerChatId, ct);
        if (draft is null)
        {
            var sent = await db.Broadcasts.AsNoTracking().FirstOrDefaultAsync(b => b.Id == draftId, ct);
            return sent is null ? (ConfirmResult.NotFound, 0) : (ConfirmResult.AlreadySent, sent.Recipients);
        }

        // The audience is evaluated at the moment of sending, not when the draft was made.
        var recipients = (await segments.GetRowsAsync(draft.Segment, ct)).Where(segments.IsReachable).Select(r => r.ChatId).ToList();
        if (recipients.Count == 0)
            return (ConfirmResult.NobodyToSend, 0);

        var now = time.GetUtcNow().UtcDateTime;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // The broadcast reuses the draft id as its primary key: a second confirmation of the same
        // draft (double tap, retried request) fails on the key instead of sending everything again.
        db.Broadcasts.Add(new Broadcast { Id = draft.Id, Segment = draft.Segment, Text = draft.Text, Recipients = recipients.Count, CreatedAt = now });
        db.ReminderDrafts.Remove(draft);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            return (ConfirmResult.AlreadySent, recipients.Count);
        }

        foreach (var chatId in recipients)
        {
            db.Outbox.Add(new OutboxMessage
            {
                Type = OutboxType.SendReminder,
                ChatId = chatId,
                Payload = draft.Id.ToString("N"),
                CreatedAt = now,
                NextAttemptAt = now,
            });
        }

        // Marked at queue time, so the cooldown holds even while messages are still waiting in the queue.
        await db.Customers.Where(c => recipients.Contains(c.ChatId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastReminderAt, now), ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        logger.LogInformation("Reminder {BroadcastId} queued for {Count} people in segment {Segment}", draft.Id, recipients.Count, draft.Segment);
        return (ConfirmResult.Queued, recipients.Count);
    }
}
