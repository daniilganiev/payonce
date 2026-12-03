using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayOnce.Customers;
using PayOnce.Data;
using PayOnce.Delivery;
using PayOnce.Tests.Infrastructure;

namespace PayOnce.Tests;

public sealed class RemindersAndSegmentsTests : IAsyncLifetime
{
    private const long Owner = 1;
    private readonly TestApp _app = new();

    public Task InitializeAsync()
    {
        _app.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Each_person_lands_in_the_segment_where_they_stopped()
    {
        var now = DateTime.UtcNow;
        await SeedAsync(db =>
        {
            AddCustomer(db, 10);
            AddCustomer(db, 11, FunnelStep.ClickedBuy);
            AddCustomer(db, 12, FunnelStep.ClickedBuy);
            db.Orders.Add(Order(12, OrderStatus.Failed));
            AddCustomer(db, 13, accessUntil: now.AddDays(-1));
            db.Orders.Add(Order(13, OrderStatus.Paid));
            AddCustomer(db, 14, accessUntil: now.AddDays(10));
            db.Orders.Add(Order(14, OrderStatus.Paid));
        });

        var rows = await WithScopeAsync(sp => sp.GetRequiredService<SegmentService>().GetRowsAsync(null, CancellationToken.None));

        Assert.Equal(Segment.JustLooked, rows.Single(r => r.ChatId == 10).Segment);
        Assert.Equal(Segment.NotPaid, rows.Single(r => r.ChatId == 11).Segment);
        Assert.Equal(Segment.PaymentFailed, rows.Single(r => r.ChatId == 12).Segment);
        Assert.Equal(Segment.Expired, rows.Single(r => r.ChatId == 13).Segment);
        Assert.Equal(Segment.Active, rows.Single(r => r.ChatId == 14).Segment);
    }

    [Fact]
    public async Task Reminder_skips_demo_blocked_opted_out_and_recently_reminded_people()
    {
        await SeedAsync(db =>
        {
            AddCustomer(db, 20);
            AddCustomer(db, 21).IsDemo = true;
            AddCustomer(db, 22).BlockedAt = DateTime.UtcNow;
            AddCustomer(db, 23).RemindersOptOut = true;
            AddCustomer(db, 24).LastReminderAt = DateTime.UtcNow.AddDays(-1);
            AddCustomer(db, 25).LastReminderAt = DateTime.UtcNow.AddDays(-30);
        });

        var (result, count) = await ConfirmNewDraftAsync(Segment.JustLooked);

        Assert.Equal(ConfirmResult.Queued, result);
        Assert.Equal(2, count);
        var queued = await _app.WithDbAsync(db => db.Outbox.Where(m => m.Type == OutboxType.SendReminder).Select(m => m.ChatId).ToListAsync());
        Assert.Equal([20, 25], queued.Order());
    }

    [Fact]
    public async Task Confirming_the_same_reminder_twice_sends_it_once()
    {
        await SeedAsync(db => { AddCustomer(db, 30); AddCustomer(db, 31); });
        var draft = await WithScopeAsync(sp => sp.GetRequiredService<ReminderService>().CreateDraftAsync(Owner, Segment.JustLooked, CancellationToken.None));

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            WithScopeAsync(sp => sp.GetRequiredService<ReminderService>().ConfirmAsync(draft.Id, Owner, CancellationToken.None))));

        Assert.Single(results, r => r.Result == ConfirmResult.Queued);
        Assert.Equal(1, await _app.WithDbAsync(db => db.Broadcasts.CountAsync()));
        Assert.Equal(2, await _app.WithDbAsync(db => db.Outbox.CountAsync(m => m.Type == OutboxType.SendReminder)));
    }

    [Fact]
    public async Task Person_who_blocked_the_bot_is_marked_and_not_retried()
    {
        await SeedAsync(db => { AddCustomer(db, 40); AddCustomer(db, 41); });
        _app.Notifier.BlockedChats.Add(41);
        await ConfirmNewDraftAsync(Segment.JustLooked);

        await WithScopeAsync(sp => sp.GetRequiredService<OutboxProcessor>().ProcessDueAsync(CancellationToken.None));

        Assert.Equal([40L], _app.Notifier.Reminded);
        var blocked = await _app.WithDbAsync(db => db.Customers.SingleAsync(c => c.ChatId == 41));
        Assert.NotNull(blocked.BlockedAt);
        Assert.Equal(0, await _app.WithDbAsync(db => db.Outbox.CountAsync(m => m.ProcessedAt == null)));
    }

    [Fact]
    public async Task Payment_opens_the_first_module_and_renewal_extends_access()
    {
        await SeedAsync(db => AddCustomer(db, 1001));
        var first = await _app.CreateOrderAsync(1001);
        await _app.CreateClient().SendAsync(TestApp.SignedWebhook(TestApp.Success(first)));

        var afterFirst = await _app.WithDbAsync(db => db.Customers.SingleAsync(c => c.ChatId == 1001));
        Assert.Equal(1, afterFirst.ModulesUnlocked);
        Assert.NotNull(afterFirst.AccessUntil);

        var renewal = await _app.CreateOrderAsync(1001);
        await _app.CreateClient().SendAsync(TestApp.SignedWebhook(TestApp.Success(renewal)));

        var afterRenewal = await _app.WithDbAsync(db => db.Customers.SingleAsync(c => c.ChatId == 1001));
        Assert.True(afterRenewal.AccessUntil > afterFirst.AccessUntil!.Value.AddDays(1));
    }

    private Task<(ConfirmResult Result, int Recipients)> ConfirmNewDraftAsync(Segment segment) => WithScopeAsync(async sp =>
    {
        var reminders = sp.GetRequiredService<ReminderService>();
        var draft = await reminders.CreateDraftAsync(Owner, segment, CancellationToken.None);
        return await reminders.ConfirmAsync(draft.Id, Owner, CancellationToken.None);
    });

    private async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    private Task SeedAsync(Action<AppDbContext> seed) => _app.WithDbAsync(async db =>
    {
        seed(db);
        await db.SaveChangesAsync();
    });

    private static Customer AddCustomer(AppDbContext db, long chatId, FunnelStep? step = null, DateTime? accessUntil = null)
    {
        var customer = new Customer { ChatId = chatId, FirstName = $"User {chatId}", CreatedAt = DateTime.UtcNow, AccessUntil = accessUntil };
        db.Customers.Add(customer);
        db.FunnelEvents.Add(new FunnelEvent { ChatId = chatId, Step = FunnelStep.Started, At = DateTime.UtcNow });
        if (step is { } s)
            db.FunnelEvents.Add(new FunnelEvent { ChatId = chatId, Step = s, At = DateTime.UtcNow });
        return customer;
    }

    private static Order Order(long chatId, OrderStatus status) => new()
    {
        Id = Guid.NewGuid(), ChatId = chatId, AmountKopecks = TestApp.Price, Status = status, CreatedAt = DateTime.UtcNow,
        PaidAt = status == OrderStatus.Paid ? DateTime.UtcNow : null,
    };
}
