using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PayOnce.Bot;
using PayOnce.Delivery;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Hosting;

/// <summary>
/// Finishes queued work (access delivery, failure notices, reminders) inside the current request.
/// In OnRequest mode the host may freeze the app as soon as the response is sent, so nothing is left for "later".
/// </summary>
public sealed class WorkDrainer(
    IServiceScopeFactory scopeFactory, PayOnce.Data.SqliteSnapshotStore snapshots, IOptions<WorkerOptions> options, ILogger<WorkDrainer> logger)
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    public bool Enabled => options.Value.Mode == WorkMode.OnRequest;

    public async Task DrainIfOnRequestAsync(CancellationToken ct)
    {
        if (!Enabled)
            return;

        var started = DateTime.UtcNow;
        try
        {
            while (DateTime.UtcNow - started < Budget)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().ProcessDueAsync(ct) < OutboxProcessor.BatchSize)
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever is left stays in the outbox and is picked up by the next request or timer call.
            logger.LogError(ex, "Draining the outbox failed");
        }

        // Last step of every request: changes made by it and by the drain reach persistent storage.
        await snapshots.SaveIfDirtyAsync(ct);
    }
}

public static class ServerlessEndpoints
{
    public const string TelegramWebhookPath = "/telegram/webhook";
    public const string TickPath = "/internal/tick";
    private const string TelegramSecretHeader = "X-Telegram-Bot-Api-Secret-Token";

    public static IEndpointRouteBuilder MapServerlessEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(TelegramWebhookPath, HandleTelegramAsync);
        // Cloud timers cannot add headers, so the tick secret is part of the path.
        app.MapPost(TickPath + "/{secret}", HandleTickAsync);
        return app;
    }

    private static async Task<IResult> HandleTelegramAsync(
        HttpRequest request,
        IOptions<BotOptions> options,
        IServiceProvider services,
        WorkDrainer drainer,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        if (options.Value.UpdateMode != BotUpdateMode.Webhook || !SecretMatches(request, TelegramSecretHeader, options.Value.WebhookSecret))
            return Results.NotFound();

        var update = await JsonSerializer.DeserializeAsync<Update>(request.Body, JsonBotAPI.Options, ct);
        if (update is null)
            return Results.BadRequest();

        try
        {
            await services.GetRequiredService<UpdateRouter>().HandleAsync(update, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Answer 200 anyway: Telegram would otherwise resend the same update again and again.
            loggerFactory.CreateLogger(typeof(ServerlessEndpoints)).LogError(ex, "Failed to handle update {UpdateId}", update.Id);
        }

        await drainer.DrainIfOnRequestAsync(ct);
        return Results.Ok();
    }

    private static async Task<IResult> HandleTickAsync(string secret, IOptions<WorkerOptions> options, WorkDrainer drainer, CancellationToken ct)
    {
        if (!drainer.Enabled || !Matches(secret, options.Value.TickSecret))
            return Results.NotFound();

        await drainer.DrainIfOnRequestAsync(ct);
        return Results.Ok();
    }

    private static bool SecretMatches(HttpRequest request, string header, string? expected) =>
        Matches(request.Headers[header].ToString(), expected);

    // Constant-time comparison; an endpoint without a configured secret never opens.
    private static bool Matches(string actual, string? expected) =>
        !string.IsNullOrEmpty(expected) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual), Encoding.UTF8.GetBytes(expected));
}

/// <summary>Webhook mode: points Telegram at this app on start, unless the webhook already has this address.</summary>
public sealed class WebhookRegistrar(ITelegramBotClient bot, IOptions<BotOptions> options, ILogger<WebhookRegistrar> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        var o = options.Value;
        if (string.IsNullOrWhiteSpace(o.PublicUrl) || string.IsNullOrWhiteSpace(o.WebhookSecret))
        {
            logger.LogError("Webhook mode needs Bot:PublicUrl and Bot:WebhookSecret");
            return;
        }

        var url = o.PublicUrl.TrimEnd('/') + ServerlessEndpoints.TelegramWebhookPath;

        // Startup must not hang when Telegram is unreachable: the request that woke the app is waiting.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        ct = timeout.Token;
        try
        {
            var info = await bot.GetWebhookInfo(ct);
            if (info.Url == url)
                return;

            await bot.SetWebhook(url, secretToken: o.WebhookSecret,
                allowedUpdates: [UpdateType.Message, UpdateType.CallbackQuery], cancellationToken: ct);
            logger.LogInformation("Telegram webhook set to {Url}", url);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not register the Telegram webhook");
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
