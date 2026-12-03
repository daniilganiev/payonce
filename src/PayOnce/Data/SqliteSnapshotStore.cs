using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;

namespace PayOnce.Data;

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>
    /// For hosts whose only persistent storage is a network mount (an object-storage bucket):
    /// the app works on a local copy of the database and saves a consolidated snapshot here after
    /// each request that changed data. Empty means the database lives where the connection string says.
    /// </summary>
    public string? SnapshotPath { get; set; }
}

/// <summary>
/// Keeps SQLite off the network mount: SQLite's journals and locks are slow and unsafe there.
/// Suited to a single instance (a demo); a multi-instance deployment needs a database server.
/// </summary>
public sealed class SqliteSnapshotStore(IOptions<DatabaseOptions> options, IConfiguration configuration, ILogger<SqliteSnapshotStore> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _dirty;

    public bool Enabled => !string.IsNullOrWhiteSpace(options.Value.SnapshotPath);

    private string WorkingPath => new SqliteConnectionStringBuilder(configuration.GetConnectionString("Default")).DataSource;

    public void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    /// <summary>On start: bring the saved database (and any journal left by older versions) to the local disk.</summary>
    public void Restore()
    {
        if (!Enabled)
            return;

        var snapshot = options.Value.SnapshotPath!;
        if (!File.Exists(snapshot))
        {
            logger.LogInformation("No database snapshot yet, starting with an empty database");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(WorkingPath))!);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            if (File.Exists(snapshot + suffix))
                File.Copy(snapshot + suffix, WorkingPath + suffix, overwrite: true);
        }

        logger.LogInformation("Database restored from {Snapshot}", snapshot);
    }

    /// <summary>After a request: if data changed, save one consolidated file to the mount.</summary>
    public async Task SaveIfDirtyAsync(CancellationToken ct)
    {
        if (!Enabled || Interlocked.Exchange(ref _dirty, 0) == 0)
            return;

        await _gate.WaitAsync(ct);
        try
        {
            var snapshot = options.Value.SnapshotPath!;
            var local = Path.Combine(Path.GetTempPath(), $"payonce-snapshot-{Guid.NewGuid():N}.db");

            // VACUUM INTO writes a complete, journal-free copy of the database in one pass.
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = WorkingPath, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "VACUUM INTO $path";
                command.Parameters.AddWithValue("$path", local);
                await command.ExecuteNonQueryAsync(ct);
            }

            // Upload under a temporary name, then replace: a crash mid-upload leaves the previous snapshot intact.
            File.Copy(local, snapshot + ".new", overwrite: true);
            File.Move(snapshot + ".new", snapshot, overwrite: true);
            File.Delete(local);
            foreach (var stale in new[] { snapshot + "-wal", snapshot + "-shm" })
                if (File.Exists(stale))
                    File.Delete(stale);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MarkDirty();
            logger.LogError(ex, "Saving the database snapshot failed; will retry after the next request");
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Marks the database as changed whenever EF Core runs a write command (including ExecuteUpdate/Delete).</summary>
public sealed class SnapshotDirtyInterceptor(SqliteSnapshotStore store) : DbCommandInterceptor
{
    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
    {
        Track(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken ct = default)
    {
        Track(command);
        return ValueTask.FromResult(result);
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Track(command);
        return result;
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Track(command);
        return result;
    }

    private void Track(DbCommand command)
    {
        var text = command.CommandText.TrimStart();
        if (!text.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            store.MarkDirty();
    }
}
