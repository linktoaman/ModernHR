using System.Collections.Immutable;
using System.Data;
using System.Text.Json;
using HRConnect.Grievance.Oversight;
using Npgsql;
using NpgsqlTypes;

namespace HRConnect.Grievance.Persistence;

internal interface IPublishedSnapshotReader
{
    Task<PublishedSnapshot?> ReadAsync(string version, string periodId, string sliceId, CancellationToken token);
}

internal interface ISnapshotJournal
{
    Task<bool> TryPublishAsync(string version, DateTimeOffset expiresAt,
        Func<ImmutableArray<PublishedSnapshot>, CancellationToken, Task<ImmutableArray<PublishedSnapshot>>> check,
        CancellationToken token);

    Task<bool> WithdrawAsync(string version, CancellationToken token);
}

internal static class SnapshotDatabase
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static NpgsqlDataSource Create(string connectionString) =>
        NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(connectionString)
        {
            SslMode = SslMode.VerifyFull,
            GssEncryptionMode = GssEncryptionMode.Disable,
            IncludeErrorDetail = false,
            LogParameters = false
        }.ConnectionString);
}

internal sealed class PublishedSnapshotReader(NpgsqlDataSource source) : IPublishedSnapshotReader, IAsyncDisposable
{
    public async Task<PublishedSnapshot?> ReadAsync(string version, string periodId, string sliceId,
        CancellationToken token)
    {
        await using var command = source.CreateCommand("""
            SELECT projection::text
            FROM oversight_snapshot.available_snapshot
            WHERE version = @version AND period_id = @period AND slice_id = @slice
            """);
        command.Parameters.AddWithValue("version", version);
        command.Parameters.AddWithValue("period", periodId);
        command.Parameters.AddWithValue("slice", sliceId);
        return await command.ExecuteScalarAsync(token) is string payload
            ? JsonSerializer.Deserialize<PublishedSnapshot>(payload, SnapshotDatabase.Json) : null;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}

internal sealed class SnapshotStore(NpgsqlDataSource source) : ISnapshotJournal, IAsyncDisposable
{
    public async Task<bool> TryPublishAsync(string version, DateTimeOffset expiresAt,
        Func<ImmutableArray<PublishedSnapshot>, CancellationToken, Task<ImmutableArray<PublishedSnapshot>>> check,
        CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await LockJournalAsync(connection, transaction, token);

        var history = ImmutableArray.CreateBuilder<PublishedSnapshot>();
        await using (var load = new NpgsqlCommand("""
            SELECT version, projections::text FROM oversight_snapshot.snapshot_release ORDER BY published_at, version
            """, connection, transaction))
        await using (var reader = await load.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (reader.GetString(0) == version)
                {
                    return false;
                }

                history.AddRange(JsonSerializer.Deserialize<ImmutableArray<PublishedSnapshot>>(
                    reader.GetString(1), SnapshotDatabase.Json));
            }
        }

        var reviewed = await check(history.ToImmutable(), token);
        if (reviewed.IsDefaultOrEmpty)
        {
            return false;
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO oversight_snapshot.snapshot_release (version, projections, expires_at)
            SELECT @version, @projections, @expiry WHERE @expiry > clock_timestamp()
            """, connection, transaction);
        insert.Parameters.AddWithValue("version", version);
        insert.Parameters.AddWithValue("projections", NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(reviewed, SnapshotDatabase.Json));
        insert.Parameters.AddWithValue("expiry", expiresAt.ToUniversalTime());
        if (await insert.ExecuteNonQueryAsync(token) != 1)
        {
            return false;
        }

        await transaction.CommitAsync(token);
        return true;
    }

    public async Task<bool> WithdrawAsync(string version, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await LockJournalAsync(connection, transaction, token);
        await using var command = new NpgsqlCommand("""
            UPDATE oversight_snapshot.snapshot_release SET withdrawn_at = clock_timestamp()
            WHERE version = @version AND withdrawn_at IS NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("version", version);
        var changed = await command.ExecuteNonQueryAsync(token) == 1;
        await transaction.CommitAsync(token);
        return changed;
    }

    private static async Task LockJournalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(724186001, 1)",
            connection, transaction);
        await command.ExecuteNonQueryAsync(token);
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
