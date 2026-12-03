using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using PayOnce.Delivery;
using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace PayOnce.Bot;

/// <summary>
/// One token bucket for all outgoing bulk messages of the bot, shared by every scope:
/// Telegram limits the bot as a whole (about 30 messages per second), not per request.
/// </summary>
public sealed class TelegramRateLimiter : IDisposable
{
    private readonly TokenBucketRateLimiter _limiter;

    public TelegramRateLimiter(IOptions<ReminderOptions> options)
    {
        var perSecond = options.Value.MessagesPerSecond;
        _limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = perSecond,
            TokensPerPeriod = perSecond,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1),
            QueueLimit = int.MaxValue,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true,
        });
    }

    /// <summary>Waits for a slot, then sends, translating Telegram's "blocked" and "slow down" answers.</summary>
    public async Task SendAsync(long chatId, Func<Task> send, CancellationToken ct)
    {
        using var lease = await _limiter.AcquireAsync(1, ct);
        try
        {
            await send();
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 403 || (ex.ErrorCode == 400 && ex.Message.Contains("chat not found")))
        {
            throw new RecipientBlockedException(chatId);
        }
        catch (ApiRequestException ex) when (ex.ErrorCode == 429)
        {
            throw new RetryLaterException(TimeSpan.FromSeconds(ex.Parameters?.RetryAfter ?? 5));
        }
    }

    public void Dispose() => _limiter.Dispose();
}

/// <summary>Invite to the buyers' group: one-time link when the bot administers the group, otherwise a fixed link.</summary>
public sealed class CommunityInvites(ITelegramBotClient bot, IOptions<ProductOptions> product, TimeProvider time, ILogger<CommunityInvites> logger)
{
    public async Task<string?> CreateAsync(long chatId, CancellationToken ct)
    {
        var p = product.Value;
        if (p.CommunityChatId is { } groupId)
        {
            try
            {
                // member_limit = 1: the link works for one person and cannot be passed on.
                var link = await bot.CreateChatInviteLink(groupId, name: $"buyer {chatId}",
                    expireDate: time.GetUtcNow().UtcDateTime.AddDays(1), memberLimit: 1, cancellationToken: ct);
                return link.InviteLink;
            }
            catch (ApiRequestException ex)
            {
                logger.LogWarning(ex, "Could not create an invite link: is the bot an admin of the group?");
            }
        }

        return string.IsNullOrWhiteSpace(p.CommunityInviteUrl) ? null : p.CommunityInviteUrl;
    }
}
