using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PayOnce.Hosting;
using PayOnce.Tests.Infrastructure;

namespace PayOnce.Tests;

public sealed class SnapshotStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"payonce-snapshot-test-{Guid.NewGuid():N}");

    [Fact]
    public async Task Data_written_before_a_restart_survives_through_the_snapshot()
    {
        var snapshot = Path.Combine(_folder, "bucket", "payonce.db");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);

        // First "container": writes an order; the end of the request saves the snapshot.
        await using (var first = Start(Path.Combine(_folder, "first.db"), snapshot))
        {
            await first.CreateOrderAsync(chatId: 777);
            await using var scope = first.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<WorkDrainer>().DrainIfOnRequestAsync(CancellationToken.None);
        }

        Assert.True(File.Exists(snapshot));
        Assert.False(File.Exists(snapshot + "-wal"));

        // Second "container": a fresh local disk, restored from the snapshot.
        await using var second = Start(Path.Combine(_folder, "second.db"), snapshot);
        Assert.Equal(1, await second.WithDbAsync(db => db.Orders.CountAsync(o => o.ChatId == 777)));
    }

    private static TestApp Start(string workingDb, string snapshot)
    {
        var app = new TestApp(b =>
        {
            b.UseSetting("ConnectionStrings:Default", $"Data Source={workingDb}");
            b.UseSetting("Database:SnapshotPath", snapshot);
            b.UseSetting("Workers:Mode", "OnRequest");
        });
        app.CreateClient();
        return app;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }
}
