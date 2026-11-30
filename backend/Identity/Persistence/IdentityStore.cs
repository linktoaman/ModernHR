using System.Data;
using HRConnect.Identity.Eligibility;
using HRConnect.Identity.Sessions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HRConnect.Identity.Persistence;

public interface IIdentityStore
{
    Task<bool> PublishAsync(EligibilitySnapshot snapshot, CancellationToken cancellationToken);
    Task<DateTimeOffset?> ReadActiveTimestampAsync(CancellationToken cancellationToken);
    /// <summary>Runs the operation only against a currently eligible account, keeping the eligibility decision consistent with activation.</summary>
    Task<TResult?> ForEligibleAccountAsync<TResult>(string employeeId,
        Func<IEligibleCaseAccess, CancellationToken, Task<TResult?>> operation, CancellationToken cancellationToken)
        where TResult : class;
}

public interface IEligibleCaseAccess
{
    Task<Guid?> LinkAsync(Guid caseId, Guid newReporterReference, bool namedSubmission, CancellationToken cancellationToken);
    Task<bool> OwnsAsync(Guid caseId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> ListAsync(CancellationToken cancellationToken);
}

internal sealed class PostgresIdentityStore(NpgsqlDataSource dataSource, IOptions<IdentityPilotOptions> options, TimeProvider clock)
    : IIdentityStore
{
    public async Task<bool> PublishAsync(EligibilitySnapshot snapshot, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using var activate = new NpgsqlCommand("""
            INSERT INTO identity_data.eligibility_snapshot AS active (singleton, revision, as_of)
            VALUES (true, @revision, @asOf)
            ON CONFLICT (singleton) DO UPDATE SET revision = EXCLUDED.revision, as_of = EXCLUDED.as_of
            WHERE active.revision < EXCLUDED.revision AND active.as_of <= EXCLUDED.as_of
            """, connection, transaction);
        activate.Parameters.AddWithValue("revision", snapshot.Revision);
        activate.Parameters.AddWithValue("asOf", snapshot.AsOf.UtcDateTime);
        var activated = await activate.ExecuteNonQueryAsync(cancellationToken) == 1;

        var identifiers = snapshot.Rows.Select(row => row.EmployeeId).ToArray();
        var decisions = snapshot.Rows.Select(row => row.Eligible).ToArray();
        if (!activated)
        {
            await using var replay = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM identity_data.eligibility_snapshot
                    WHERE singleton AND revision = @revision AND as_of = @asOf)
                    AND NOT EXISTS (
                        SELECT 1 FROM identity_data.employee_eligibility AS stored
                        FULL JOIN unnest(@identifiers, @decisions) AS staged(employee_id, eligible)
                            USING (employee_id)
                        WHERE stored.eligible IS DISTINCT FROM staged.eligible)
                """, connection, transaction);
            replay.Parameters.AddWithValue("revision", snapshot.Revision);
            replay.Parameters.AddWithValue("asOf", snapshot.AsOf.UtcDateTime);
            replay.Parameters.AddWithValue("identifiers", identifiers);
            replay.Parameters.AddWithValue("decisions", decisions);
            return await replay.ExecuteScalarAsync(cancellationToken) is true;
        }

        await using var clear = new NpgsqlCommand("DELETE FROM identity_data.employee_eligibility", connection, transaction);
        await clear.ExecuteNonQueryAsync(cancellationToken);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO identity_data.employee_eligibility (employee_id, eligible)
            SELECT employee_id, eligible FROM unnest(@identifiers, @decisions) AS staged(employee_id, eligible)
            """, connection, transaction);
        insert.Parameters.AddWithValue("identifiers", identifiers);
        insert.Parameters.AddWithValue("decisions", decisions);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<DateTimeOffset?> ReadActiveTimestampAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT as_of FROM identity_data.eligibility_snapshot WHERE singleton");
        return ToTimestamp(await command.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<TResult?> ForEligibleAccountAsync<TResult>(string employeeId,
        Func<IEligibleCaseAccess, CancellationToken, Task<TResult?>> operation, CancellationToken cancellationToken)
        where TResult : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await using var active = new NpgsqlCommand("""
            SELECT as_of FROM identity_data.eligibility_snapshot WHERE singleton FOR SHARE
            """, connection, transaction);
        var asOf = ToTimestamp(await active.ExecuteScalarAsync(cancellationToken));
        var maximumAge = options.Value.SnapshotMaximumAge;
        if (!EligibilitySnapshot.IsFresh(asOf, clock.GetUtcNow(), maximumAge))
        {
            return null;
        }

        await using var eligible = new NpgsqlCommand("""
            SELECT eligible FROM identity_data.employee_eligibility WHERE employee_id = @employeeId
            """, connection, transaction);
        eligible.Parameters.AddWithValue("employeeId", employeeId);
        if (await eligible.ExecuteScalarAsync(cancellationToken) is not true)
        {
            return null;
        }

        var result = await operation(new EligibleCaseAccess(employeeId, connection, transaction), cancellationToken);
        if (!EligibilitySnapshot.IsFresh(asOf, clock.GetUtcNow(), maximumAge))
        {
            return null;
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static DateTimeOffset? ToTimestamp(object? value) => value is DateTime timestamp ? new(timestamp) : null;

    private sealed class EligibleCaseAccess(string employeeId, NpgsqlConnection connection, NpgsqlTransaction transaction)
        : IEligibleCaseAccess
    {
        public async Task<Guid?> LinkAsync(Guid caseId, Guid newReporterReference, bool namedSubmission,
            CancellationToken cancellationToken)
        {
            await using var insert = Command("""
                INSERT INTO identity_data.case_ownership (case_id, employee_id, reporter_reference, named_submission)
                VALUES (@caseId, @employeeId, @reference, @named) ON CONFLICT (case_id) DO NOTHING
                """);
            insert.Parameters.AddWithValue("caseId", caseId);
            insert.Parameters.AddWithValue("reference", newReporterReference);
            insert.Parameters.AddWithValue("named", namedSubmission);
            await insert.ExecuteNonQueryAsync(cancellationToken);

            await using var read = Command("""
                SELECT reporter_reference FROM identity_data.case_ownership
                WHERE case_id = @caseId AND employee_id = @employeeId AND named_submission = @named
                """);
            read.Parameters.AddWithValue("caseId", caseId);
            read.Parameters.AddWithValue("named", namedSubmission);
            return await read.ExecuteScalarAsync(cancellationToken) is Guid reference ? reference : null;
        }

        public async Task<bool> OwnsAsync(Guid caseId, CancellationToken cancellationToken)
        {
            await using var command = Command("""
                SELECT EXISTS (SELECT 1 FROM identity_data.case_ownership
                    WHERE case_id = @caseId AND employee_id = @employeeId)
                """);
            command.Parameters.AddWithValue("caseId", caseId);
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        }

        public async Task<IReadOnlyList<Guid>> ListAsync(CancellationToken cancellationToken)
        {
            await using var command = Command("""
                SELECT case_id FROM identity_data.case_ownership WHERE employee_id = @employeeId ORDER BY case_id
                """);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var caseIds = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                caseIds.Add(reader.GetGuid(0));
            }
            return caseIds;
        }

        private NpgsqlCommand Command(string sql)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("employeeId", employeeId);
            return command;
        }
    }
}
