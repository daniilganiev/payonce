using System.Text;
using System.Text.Json;
using PayOnce.Data;
using PayOnce.Delivery;
using PayOnce.Payments;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PayOnce.Tests.Infrastructure;

/// <summary>The real application with its own temporary SQLite database, no bot and no background workers.</summary>
public sealed class TestApp(Action<IWebHostBuilder>? configure = null) : WebApplicationFactory<Program>
{
    public const string Secret = "test-webhook-secret-0123456789";
    public const long Price = 499000;

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"payonce-test-{Guid.NewGuid():N}.db");

    public FakeNotifier Notifier { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", $"Data Source={_dbPath}");
        builder.UseSetting("Payments:WebhookSecret", Secret);
        builder.UseSetting("Product:PriceKopecks", Price.ToString());
        builder.UseSetting("Bot:Token", "");
        builder.UseSetting("Ai:ApiKey", "");
        builder.UseSetting("Workers:OutboxEnabled", "false");
        builder.UseSetting("Workers:SeedDemoData", "false");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ICustomerNotifier>();
            services.AddSingleton<ICustomerNotifier>(Notifier);
        });

        configure?.Invoke(builder);
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public Task WithDbAsync(Func<AppDbContext, Task> action) =>
        WithDbAsync(async db => { await action(db); return 0; });

    public async Task<Order> CreateOrderAsync(long chatId = 1001)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(), ChatId = chatId, AmountKopecks = Price,
            Status = OrderStatus.Pending, CreatedAt = DateTime.UtcNow,
        };
        await WithDbAsync(async db =>
        {
            db.Orders.Add(order);
            await db.SaveChangesAsync();
        });
        return order;
    }

    public static HttpRequestMessage SignedWebhook(
        PaymentNotificationDto notification, string secret = Secret, DateTimeOffset? signedAt = null)
    {
        var body = JsonSerializer.Serialize(notification, JsonSerializerOptions.Web);
        var timestamp = (signedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        var request = new HttpRequestMessage(HttpMethod.Post, PaymentWebhookEndpoint.Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebhookSignature.TimestampHeader, timestamp.ToString());
        request.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Compute(secret, timestamp, body));
        return request;
    }

    public static PaymentNotificationDto Success(Order order, string? eventId = null) =>
        new(eventId ?? $"evt_{Guid.NewGuid():N}", order.Id, PaymentNotificationDto.Succeeded, order.AmountKopecks, null);

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }
}

public sealed class FakeNotifier : ICustomerNotifier
{
    private int _failuresLeft;
    private int _deliveries;

    public int Deliveries => _deliveries;

    public void FailNextSends(int count) => _failuresLeft = count;

    public Task SendAccessAsync(long chatId, bool renewal, CancellationToken ct)
    {
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
            throw new HttpRequestException("Telegram is unavailable");

        Interlocked.Increment(ref _deliveries);
        return Task.CompletedTask;
    }

    public Task SendPaymentFailedAsync(long chatId, Guid orderId, string? reason, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Chats that "blocked the bot": sending to them fails like Telegram's 403.</summary>
    public HashSet<long> BlockedChats { get; } = [];

    public System.Collections.Concurrent.ConcurrentBag<long> Reminded { get; } = [];

    public Task SendReminderAsync(long chatId, string text, PayOnce.Data.Segment segment, CancellationToken ct)
    {
        if (BlockedChats.Contains(chatId))
            throw new RecipientBlockedException(chatId);

        Reminded.Add(chatId);
        return Task.CompletedTask;
    }
}
