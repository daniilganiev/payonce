using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace PayOnce.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<FunnelEvent> FunnelEvents => Set<FunnelEvent>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<PaymentNotification> PaymentNotifications => Set<PaymentNotification>();
    public DbSet<DuplicateNotification> DuplicateNotifications => Set<DuplicateNotification>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<ReminderDraft> ReminderDrafts => Set<ReminderDraft>();
    public DbSet<Broadcast> Broadcasts => Set<Broadcast>();
    public DbSet<AppState> AppState => Set<AppState>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Customer>(e =>
        {
            e.HasKey(c => c.ChatId);
            e.Property(c => c.ChatId).ValueGeneratedNever();
        });

        b.Entity<ReminderDraft>(e =>
        {
            e.Property(d => d.Id).ValueGeneratedNever();
            e.Property(d => d.Segment).HasConversion<string>();
            e.HasIndex(d => d.OwnerChatId);
        });

        b.Entity<AppState>().HasKey(s => s.Key);

        b.Entity<Broadcast>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Segment).HasConversion<string>();
        });

        b.Entity<FunnelEvent>(e =>
        {
            e.Property(f => f.Step).HasConversion<string>();
            e.HasIndex(f => new { f.Step, f.At });
        });

        b.Entity<Order>(e =>
        {
            e.Property(o => o.Status).HasConversion<string>();
            e.Property(o => o.Version).IsConcurrencyToken();
            e.HasIndex(o => o.ChatId);
            e.HasIndex(o => new { o.Status, o.PaidAt });
        });

        b.Entity<PaymentNotification>(e =>
        {
            e.Property(p => p.Result).HasConversion<string>();
            // The database, not application code, guarantees that one event is applied once,
            // even when copies arrive concurrently.
            e.HasIndex(p => p.EventId).IsUnique();
            e.HasIndex(p => p.ReceivedAt);
        });

        b.Entity<DuplicateNotification>().HasIndex(d => d.ReceivedAt);

        b.Entity<OutboxMessage>(e =>
        {
            e.Property(m => m.Type).HasConversion<string>();
            e.HasIndex(m => new { m.ProcessedAt, m.NextAttemptAt });
        });
    }
}

public static class DbUpdateExceptionExtensions
{
    private const int SqliteConstraint = 19;
    private const int SqliteConstraintUnique = 2067;
    private const int SqliteConstraintPrimaryKey = 1555;

    public static bool IsUniqueViolation(this DbUpdateException ex) =>
        ex.InnerException is SqliteException
        {
            SqliteErrorCode: SqliteConstraint,
            SqliteExtendedErrorCode: SqliteConstraintUnique or SqliteConstraintPrimaryKey,
        };
}
