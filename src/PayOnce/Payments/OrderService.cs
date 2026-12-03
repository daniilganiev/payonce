using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PayOnce.Data;

namespace PayOnce.Payments;

public sealed class OrderService(AppDbContext db, IOptions<ProductOptions> product, TimeProvider time)
{
    public async Task<bool> HasActiveAccessAsync(Customer customer, CancellationToken ct) =>
        await db.Orders.AnyAsync(o => o.ChatId == customer.ChatId && o.Status == OrderStatus.Paid, ct)
        && (customer.AccessUntil is null || customer.AccessUntil > time.GetUtcNow().UtcDateTime);

    /// <summary>An unpaid order is reused, so retries add attempts to it instead of creating new orders.</summary>
    public async Task<Order> GetOrCreateUnpaidAsync(long chatId, CancellationToken ct) =>
        await db.Orders
            .Where(o => o.ChatId == chatId && o.Status != OrderStatus.Paid)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(ct)
        ?? await CreateAsync(chatId, ct);

    public async Task<Order> CreateAsync(long chatId, CancellationToken ct)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            AmountKopecks = product.Value.PriceKopecks,
            Status = OrderStatus.Pending,
            CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        db.Orders.Add(order);
        await db.SaveChangesAsync(ct);
        return order;
    }

    public Task<Order?> FindAsync(Guid orderId, long chatId, CancellationToken ct) =>
        db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == orderId && o.ChatId == chatId, ct);
}
