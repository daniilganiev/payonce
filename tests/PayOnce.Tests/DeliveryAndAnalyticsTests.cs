using PayOnce.Analytics;
using PayOnce.Data;
using PayOnce.Delivery;
using PayOnce.Payments;
using PayOnce.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace PayOnce.Tests;

public sealed class DeliveryAndAnalyticsTests : IAsyncLifetime
{
    private readonly TestApp _app = new();

    public Task InitializeAsync()
    {
        _app.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Access_is_delivered_exactly_once_after_a_failed_send_is_retried()
    {
        var order = await _app.CreateOrderAsync();
        await _app.CreateClient().SendAsync(TestApp.SignedWebhook(TestApp.Success(order)));
        _app.Notifier.FailNextSends(1);

        await ProcessOutboxAsync();
        var afterFailure = await _app.WithDbAsync(db => db.Outbox.SingleAsync());
        Assert.Null(afterFailure.ProcessedAt);
        Assert.Equal(1, afterFailure.Attempts);
        Assert.Equal(0, _app.Notifier.Deliveries);

        // Make the retry due now instead of waiting for the backoff.
        await _app.WithDbAsync(db => db.Outbox.ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1))));
        await ProcessOutboxAsync();
        await ProcessOutboxAsync();

        Assert.NotNull((await _app.WithDbAsync(db => db.Outbox.SingleAsync())).ProcessedAt);
        Assert.Equal(1, _app.Notifier.Deliveries);
    }

    [Fact]
    public async Task Funnel_counts_people_not_clicks_and_recovered_revenue_counts_paid_after_failure()
    {
        var now = DateTime.UtcNow.AddMinutes(-5);
        await _app.WithDbAsync(async db =>
        {
            // Person 1 clicks "Buy" three times and pays after a failed attempt; person 2 only looks.
            db.FunnelEvents.AddRange(
                new FunnelEvent { ChatId = 1, Step = FunnelStep.Started, At = now },
                new FunnelEvent { ChatId = 1, Step = FunnelStep.ClickedBuy, At = now },
                new FunnelEvent { ChatId = 1, Step = FunnelStep.ClickedBuy, At = now },
                new FunnelEvent { ChatId = 1, Step = FunnelStep.ClickedBuy, At = now },
                new FunnelEvent { ChatId = 1, Step = FunnelStep.Paid, At = now },
                new FunnelEvent { ChatId = 2, Step = FunnelStep.Started, At = now });
            db.Orders.Add(new Order
            {
                Id = Guid.NewGuid(), ChatId = 1, AmountKopecks = TestApp.Price, Status = OrderStatus.Paid,
                FailedAttempts = 1, CreatedAt = now, PaidAt = now,
            });
            await db.SaveChangesAsync();
        });

        var summary = await _app.WithDbAsync(db =>
            ActivatorUtilities.CreateInstance<AnalyticsService>(_app.Services, db).GetSummaryAsync(30, CancellationToken.None));

        Assert.Equal(2, summary.Funnel.Single(s => s.Step == FunnelStep.Started).Users);
        Assert.Equal(1, summary.Funnel.Single(s => s.Step == FunnelStep.ClickedBuy).Users);
        Assert.Equal(0.5, summary.Funnel.Single(s => s.Step == FunnelStep.ClickedBuy).ConversionFromPrevious);
        Assert.Equal(TestApp.Price, summary.RevenueKopecks);
        Assert.Equal(TestApp.Price, summary.RecoveredRevenueKopecks);
        Assert.Equal(30, summary.RevenueByDay.Count);
    }

    private async Task ProcessOutboxAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().ProcessDueAsync(CancellationToken.None);
    }
}
