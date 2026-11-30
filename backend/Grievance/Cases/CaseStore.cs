using System.Text.Json;
using HRConnect.Grievance.Employee;
using Npgsql;
using NpgsqlTypes;

namespace HRConnect.Grievance.Cases;

public sealed record StagedCase(Guid CaseId, byte[] Fingerprint, string PolicyStamp, bool Named, bool Committed);

public interface ICaseStore
{
    Task<StagedCase?> FindRetryAsync(byte[] retryKey, CancellationToken token);
    Task<StagedCase> StageAsync(byte[] retryKey, byte[] fingerprint, Guid caseId, DateTimeOffset submittedAt,
        string policyVersion, string policyStamp, IntakeDecision decision, string status, string guidance,
        CancellationToken token);
    Task ActivateAsync(Guid caseId, ReporterLink link, CancellationToken token);
    Task<EmployeeCase?> ReadAsync(Guid caseId, CancellationToken token);
    Task<IReadOnlyList<EmployeeCase>> ListAsync(Guid[] caseIds, CancellationToken token);
}

internal sealed class PostgresCaseStore(NpgsqlDataSource dataSource) : ICaseStore
{
    public async Task<StagedCase?> FindRetryAsync(byte[] retryKey, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT case_id, fingerprint, policy_stamp, named, committed_at IS NOT NULL
            FROM case_data.case_record WHERE retry_key = @retry_key
            """);
        command.Parameters.AddWithValue("retry_key", retryKey);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetGuid(0), reader.GetFieldValue<byte[]>(1), reader.GetString(2), reader.GetBoolean(3),
                reader.GetBoolean(4)) : null;
    }

    public async Task<StagedCase> StageAsync(byte[] retryKey, byte[] fingerprint, Guid caseId,
        DateTimeOffset submittedAt, string policyVersion, string policyStamp, IntakeDecision decision, string status,
        string guidance, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO case_data.case_record (case_id, retry_key, fingerprint, submitted_at, policy_version,
                policy_stamp, mode, named, category_id, answers, flags, conflict, suggested_route, planned_queue,
                planned_grant, employee_status, employee_guidance)
            VALUES (@case_id, @retry_key, @fingerprint, @submitted_at, @policy_version, @policy_stamp, @mode, @named,
                @category_id, @answers, @flags, @conflict, @suggested_route, @planned_queue, @planned_grant, @status, @guidance)
            ON CONFLICT (retry_key) DO NOTHING
            """);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("retry_key", retryKey);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        command.Parameters.AddWithValue("submitted_at", submittedAt);
        command.Parameters.AddWithValue("policy_version", policyVersion);
        command.Parameters.AddWithValue("policy_stamp", policyStamp);
        command.Parameters.AddWithValue("mode", decision.Mode.Id);
        command.Parameters.AddWithValue("named", decision.Mode.Named);
        command.Parameters.AddWithValue("category_id", decision.CategoryId);
        command.Parameters.AddWithValue("answers", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(decision.Answers));
        command.Parameters.AddWithValue("flags", decision.Flags);
        command.Parameters.AddWithValue("conflict", decision.Conflict);
        command.Parameters.AddWithValue("suggested_route", NpgsqlDbType.Text, (object?)decision.SuggestedRoute ?? DBNull.Value);
        command.Parameters.AddWithValue("planned_queue", decision.InitialAccess.Queue);
        command.Parameters.AddWithValue("planned_grant", decision.InitialAccess.Grant);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("guidance", guidance);
        await command.ExecuteNonQueryAsync(token);

        return await FindRetryAsync(retryKey, token) ?? throw new InvalidOperationException("Case reservation unavailable.");
    }

    public async Task ActivateAsync(Guid caseId, ReporterLink link, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE case_data.case_record
            SET reporter_reference = @reference, named_label = @label, current_queue = planned_queue,
                current_grant = planned_grant, committed_at = clock_timestamp()
            WHERE case_id = @case_id AND committed_at IS NULL
            """);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("reference", link.ReporterReference);
        command.Parameters.AddWithValue("label", NpgsqlDbType.Text, (object?)link.NamedLabel ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<EmployeeCase?> ReadAsync(Guid caseId, CancellationToken token) =>
        (await ListAsync([caseId], token)).SingleOrDefault();

    public async Task<IReadOnlyList<EmployeeCase>> ListAsync(Guid[] caseIds, CancellationToken token)
    {
        if (caseIds.Length == 0)
        {
            return [];
        }

        await using var command = dataSource.CreateCommand("""
            SELECT case_id, category_id, employee_status, mode, submitted_at, employee_guidance
            FROM case_data.case_record WHERE committed_at IS NOT NULL AND case_id = ANY(@case_ids)
            ORDER BY submitted_at DESC, case_id
            """);
        command.Parameters.AddWithValue("case_ids", caseIds);
        await using var reader = await command.ExecuteReaderAsync(token);
        List<EmployeeCase> results = [];
        while (await reader.ReadAsync(token))
        {
            results.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetFieldValue<DateTimeOffset>(4), reader.GetString(5)));
        }
        return results;
    }
}
