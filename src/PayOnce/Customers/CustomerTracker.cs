using Microsoft.EntityFrameworkCore;
using PayOnce.Data;
using Telegram.Bot.Types;

namespace PayOnce.Customers;

/// <summary>Remembers who opened the bot and records each funnel step they take.</summary>
public sealed class CustomerTracker(AppDbContext db, TimeProvider time)
{
    public async Task TrackAsync(long chatId, FunnelStep step, User from, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!await db.Customers.AnyAsync(c => c.ChatId == chatId, ct))
            db.Customers.Add(new Customer { ChatId = chatId, FirstName = from.FirstName, Username = from.Username, CreatedAt = now });

        db.FunnelEvents.Add(new FunnelEvent { ChatId = chatId, Step = step, At = now });
        await db.SaveChangesAsync(ct);
    }
}
