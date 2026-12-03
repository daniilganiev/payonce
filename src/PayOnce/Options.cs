using System.ComponentModel.DataAnnotations;

namespace PayOnce;

public sealed class ProductOptions
{
    public const string Section = "Product";

    [Required] public string Title { get; set; } = "";
    [Required] public string Description { get; set; } = "";
    [Range(100, 100_000_000)] public long PriceKopecks { get; set; }
    /// <summary>Days of access after a payment; 0 means access without a time limit.</summary>
    [Range(0, 3650)] public int AccessDays { get; set; }

    /// <summary>Parts of the product. The first opens after payment, the next one when the buyer finishes the previous.</summary>
    [MinLength(1)] public List<ModuleOptions> Modules { get; set; } = [];

    /// <summary>Group for buyers. With CommunityChatId the bot (an admin there) issues one-time invite links.</summary>
    public long? CommunityChatId { get; set; }
    public string? CommunityInviteUrl { get; set; }

    /// <summary>Shown after payment when buyers are added to the group by hand.</summary>
    public string? CommunityNote { get; set; }

    /// <summary>Optional cover image for the product card, relative to the app folder.</summary>
    public string? ImagePath { get; set; }
}

public sealed class ModuleOptions
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class ReminderOptions
{
    public const string Section = "Reminders";

    /// <summary>One person gets at most one reminder in this many days.</summary>
    [Range(1, 365)] public int CooldownDays { get; set; } = 7;

    /// <summary>Kept below Telegram's ~30 messages per second for bulk sending.</summary>
    [Range(1, 30)] public int MessagesPerSecond { get; set; } = 25;

    public Dictionary<string, string> Templates { get; set; } = [];
}

public sealed class PaymentOptions
{
    public const string Section = "Payments";

    public PayOnce.Payments.PaymentMode Mode { get; set; } = PayOnce.Payments.PaymentMode.Test;

    /// <summary>Shared secret of the payment provider, used to sign webhooks (HMAC-SHA256).</summary>
    [Required, MinLength(16)] public string WebhookSecret { get; set; } = "";

    /// <summary>How old a signed webhook may be. Older ones are rejected as possible replays.</summary>
    public TimeSpan SignatureTolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Where the test payment provider sends webhooks (this service's own address).</summary>
    [Required, Url] public string ProviderCallbackBaseUrl { get; set; } = "http://localhost:5080";

    /// <summary>Share of notifications the test provider sends twice, like real providers sometimes do.</summary>
    [Range(0.0, 1.0)] public double DuplicateRate { get; set; } = 0.3;
}

public sealed class BotOptions
{
    public const string Section = "Bot";

    public string? Token { get; set; }

    /// <summary>Chat id of the shop owner: only this chat gets seller mode.</summary>
    public long OwnerChatId { get; set; }

    /// <summary>Polling for a long-running process; Webhook when Telegram must wake the app (serverless).</summary>
    public BotUpdateMode UpdateMode { get; set; } = BotUpdateMode.Polling;

    /// <summary>Public https address of the app, used to register the Telegram webhook.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Sent by Telegram with every webhook call; requests without it are rejected.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>Bot API address; empty means api.telegram.org. Set to a relay where Telegram is blocked.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Header value the relay requires, so it cannot be used as an open proxy.</summary>
    public string? RelaySecret { get; set; }
}

public enum BotUpdateMode
{
    Polling,
    Webhook,
}

public enum WorkMode
{
    /// <summary>Background loops (outbox worker, test provider queue) run all the time.</summary>
    Background,

    /// <summary>For hosts that run the app only while a request is served: work is done inside requests and on a timer call.</summary>
    OnRequest,
}

public sealed class DashboardOptions
{
    public const string Section = "Dashboard";

    /// <summary>The web dashboard and its API have no login: keep it off on a public host.</summary>
    public bool Enabled { get; set; } = true;
}

public sealed class AiOptions
{
    public const string Section = "Ai";

    [Required, Url] public string Endpoint { get; set; } = "https://openrouter.ai/api/v1";
    [Required] public string Model { get; set; } = "google/gemini-3.5-flash-lite";
    public string? ApiKey { get; set; }
}

public sealed class WorkerOptions
{
    public const string Section = "Workers";

    public WorkMode Mode { get; set; } = WorkMode.Background;
    public bool OutboxEnabled { get; set; } = true;
    public TimeSpan OutboxInterval { get; set; } = TimeSpan.FromSeconds(1);
    public bool SeedDemoData { get; set; } = true;

    /// <summary>OnRequest mode: secret header for the timer call that finishes delayed work.</summary>
    public string? TickSecret { get; set; }
}
