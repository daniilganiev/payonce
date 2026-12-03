using System.Net;
using PayOnce.Data;
using PayOnce.Payments;
using PayOnce.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace PayOnce.Tests;

public sealed class PaymentWebhookTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _client = _app.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Valid_payment_marks_order_paid_and_queues_product_delivery()
    {
        var order = await _app.CreateOrderAsync();

        var response = await _client.SendAsync(TestApp.SignedWebhook(TestApp.Success(order)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await _app.WithDbAsync(db => db.Orders.SingleAsync(o => o.Id == order.Id));
        Assert.Equal(OrderStatus.Paid, saved.Status);
        Assert.Equal(1, await _app.WithDbAsync(db => db.Outbox.CountAsync(m => m.Type == OutboxType.DeliverProduct)));
    }

    [Fact]
    public async Task Forged_signature_is_rejected_and_changes_nothing()
    {
        var order = await _app.CreateOrderAsync();

        var response = await _client.SendAsync(TestApp.SignedWebhook(TestApp.Success(order), secret: "attacker-guessed-secret"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var saved = await _app.WithDbAsync(db => db.Orders.SingleAsync(o => o.Id == order.Id));
        Assert.Equal(OrderStatus.Pending, saved.Status);
        Assert.Equal(0, await _app.WithDbAsync(db => db.Outbox.CountAsync()));
    }

    [Fact]
    public async Task Old_notification_replayed_with_a_valid_signature_is_rejected()
    {
        var order = await _app.CreateOrderAsync();

        var response = await _client.SendAsync(
            TestApp.SignedWebhook(TestApp.Success(order), signedAt: DateTimeOffset.UtcNow.AddMinutes(-10)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Amount_different_from_the_order_is_rejected()
    {
        var order = await _app.CreateOrderAsync();
        var cheaper = TestApp.Success(order) with { AmountKopecks = 100 };

        var response = await _client.SendAsync(TestApp.SignedWebhook(cheaper));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var saved = await _app.WithDbAsync(db => db.Orders.SingleAsync(o => o.Id == order.Id));
        Assert.Equal(OrderStatus.Pending, saved.Status);
    }

    [Fact]
    public async Task Ten_concurrent_copies_of_one_notification_are_applied_once()
    {
        var order = await _app.CreateOrderAsync();
        var notification = TestApp.Success(order);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => _client.SendAsync(TestApp.SignedWebhook(notification))));

        // The provider must get 200 for every copy, otherwise it keeps retrying.
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, await _app.WithDbAsync(db => db.PaymentNotifications.CountAsync()));
        Assert.Equal(9, await _app.WithDbAsync(db => db.DuplicateNotifications.CountAsync()));
        Assert.Equal(1, await _app.WithDbAsync(db => db.Outbox.CountAsync(m => m.Type == OutboxType.DeliverProduct)));
    }

    [Fact]
    public async Task Second_success_with_a_new_event_id_does_not_deliver_the_product_twice()
    {
        var order = await _app.CreateOrderAsync();

        await _client.SendAsync(TestApp.SignedWebhook(TestApp.Success(order)));
        var second = await _client.SendAsync(TestApp.SignedWebhook(TestApp.Success(order)));

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, await _app.WithDbAsync(db => db.Outbox.CountAsync(m => m.Type == OutboxType.DeliverProduct)));
    }
}
