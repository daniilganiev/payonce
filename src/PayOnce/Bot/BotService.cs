using PayOnce.Delivery;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace PayOnce.Bot;

/// <summary>Receives updates by long polling: the bot works locally, without a public address.</summary>
public sealed class BotService(
    ITelegramBotClient bot, IServiceScopeFactory scopeFactory, ILogger<BotService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var me = await bot.GetMe(stoppingToken);
            logger.LogInformation("Bot @{Username} is running", me.Username);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Bot could not start: check Bot:Token");
            return;
        }

        await bot.ReceiveAsync(
            HandleUpdateAsync,
            HandleErrorAsync,
            new ReceiverOptions { AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery], DropPendingUpdates = true },
            stoppingToken);
    }

    private async Task HandleUpdateAsync(ITelegramBotClient _, Update update, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<UpdateRouter>().HandleAsync(update, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to handle update {UpdateId}", update.Id);
        }
    }

    private Task HandleErrorAsync(ITelegramBotClient _, Exception ex, CancellationToken ct)
    {
        logger.LogWarning(ex, "Telegram polling error");
        return Task.CompletedTask;
    }
}

public static class BotServiceCollectionExtensions
{
    public static IServiceCollection AddTelegramBot(this IServiceCollection services, IConfiguration configuration)
    {
        var token = configuration[$"{BotOptions.Section}:{nameof(BotOptions.Token)}"];

        if (string.IsNullOrWhiteSpace(token))
        {
            services.AddSingleton<ICustomerNotifier, LoggingNotifier>();
            return services;
        }

        var botOptions = configuration.GetSection(BotOptions.Section).Get<BotOptions>() ?? new BotOptions();

        // ApiBaseUrl points the bot at a relay when the host cannot reach api.telegram.org directly
        // (see deploy/cloudflare-relay); the relay only serves requests carrying RelaySecret.
        services.AddHttpClient("telegram", http =>
            {
                if (!string.IsNullOrWhiteSpace(botOptions.RelaySecret))
                    http.DefaultRequestHeaders.Add("X-Relay-Secret", botOptions.RelaySecret);
            })
            .AddTypedClient<ITelegramBotClient>(http => new TelegramBotClient(
                new TelegramBotClientOptions(token, string.IsNullOrWhiteSpace(botOptions.ApiBaseUrl) ? null : botOptions.ApiBaseUrl), http));
        services.AddScoped<ICustomerNotifier, TelegramNotifier>();
        services.AddScoped<UpdateRouter>();
        services.AddBotHandlers();
        services.AddSingleton<Buyer.ProductImageCache>();
        services.AddSingleton<TelegramRateLimiter>();
        services.AddScoped<CommunityInvites>();
        if (botOptions.UpdateMode == BotUpdateMode.Webhook)
            services.AddHostedService<Hosting.WebhookRegistrar>();
        else
            services.AddHostedService<BotService>();
        return services;
    }
}
