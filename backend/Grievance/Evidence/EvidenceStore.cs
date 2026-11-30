using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Persistence;
using Npgsql;

namespace HRConnect.Grievance.Evidence;

public interface IPrivateEvidenceObjects : IPrivateEvidenceStore
{
    Task PutNewAsync(CaseEvidenceReference reference, ReadOnlyMemory<byte> content, CancellationToken token);
    Task DeleteIfPresentAsync(CaseEvidenceReference reference, CancellationToken token);
}

public sealed record ApprovedEvidenceRules(string ReviewedRevision, int MaxBytes, IReadOnlyCollection<string> MediaTypes,
    TimeSpan PendingLifetime, TimeSpan AvailableRetention);

public interface IApprovedEvidencePolicy
{
    ApprovedEvidenceRules? ForPilot(string reviewedRevision, string jurisdiction);
    ValueTask<bool> IsSafeAsync(ReadOnlyMemory<byte> content, string mediaType, CancellationToken token);
}

public interface IEvidenceMaintenance
{
    Task<bool> ReconcileOneAsync(CancellationToken token);
}

internal sealed record EvidenceMetadata(Guid EvidenceId, string MediaType, int ByteCount, DateTimeOffset AvailableAt);
internal sealed record EvidenceContent(string MediaType, byte[] Bytes);
internal sealed class EvidencePublicationUncertainException : Exception;

internal interface IEvidenceUploadRecords
{
    Task<bool> ReserveAsync(Guid? actor, CaseEvidenceReference reference, ApprovedEvidenceRules rules, CancellationToken token);
    Task<StaffActionStatus> PublishAsync(Guid? actor, CaseEvidenceReference reference, EvidenceContent content,
        ApprovedEvidenceRules rules, Func<CancellationToken, Task> put, CancellationToken token);
    Task DiscardPendingAsync(CaseEvidenceReference reference, CancellationToken token);
}

internal sealed class EvidenceStore(PostgresCaseStore cases, NpgsqlDataSource source, IPrivateEvidenceObjects objects)
    : IEvidenceUploadRecords, IEvidenceMaintenance
{
    public async Task<bool> ReserveAsync(Guid? actor, CaseEvidenceReference reference, ApprovedEvidenceRules rules,
        CancellationToken token) => await cases.GuardStaffReadAsync(actor, reference.CaseId, StaffPermission.WriteEvidence,
            "evidence_reserve", async (scope, _, transaction, cancellationToken) =>
            {
                if (scope.Closed)
                {
                    return null;
                }
                await using var command = ForReference("""
                    INSERT INTO case_data.evidence (case_id, evidence_id, policy_revision, pending_until)
                    VALUES (@case, @evidence, @policy, clock_timestamp() + @lifetime)
                    """, transaction, reference);
                command.Parameters.AddWithValue("policy", rules.ReviewedRevision);
                command.Parameters.AddWithValue("lifetime", rules.PendingLifetime);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return new object();
            }, token) is not null;

    public async Task<StaffActionStatus> PublishAsync(Guid? actor, CaseEvidenceReference reference, EvidenceContent content,
        ApprovedEvidenceRules rules, Func<CancellationToken, Task> put, CancellationToken token)
    {
        await using (var connection = await source.OpenConnectionAsync(token))
        await using (var transaction = await connection.BeginTransactionAsync(token))
        {
            await using var pending = ForReference("""
                SELECT 1 FROM case_data.evidence WHERE case_id = @case AND evidence_id = @evidence
                    AND state = 'pending' AND pending_until > clock_timestamp() FOR UPDATE
                """, transaction, reference);
            if (await pending.ExecuteScalarAsync(token) is null)
            {
                return StaffActionStatus.Invalid;
            }
            await put(token);
            await transaction.CommitAsync(token);
        }

        var staged = false;
        try
        {
            var result = await cases.GuardStaffWriteAsync(actor, reference.CaseId, StaffPermission.WriteEvidence,
                "evidence_upload", expectedRevision: null, async (transaction, cancellationToken) =>
                {
                    await using var command = ForReference("""
                        UPDATE case_data.evidence SET state = 'available', media_type = @media, byte_count = @size,
                            available_at = clock_timestamp(), retain_until = clock_timestamp() + @retention
                        WHERE case_id = @case AND evidence_id = @evidence AND policy_revision = @policy
                            AND state = 'pending' AND pending_until > clock_timestamp()
                        """, transaction, reference);
                    command.Parameters.AddWithValue("policy", rules.ReviewedRevision);
                    command.Parameters.AddWithValue("media", content.MediaType);
                    command.Parameters.AddWithValue("size", content.Bytes.Length);
                    command.Parameters.AddWithValue("retention", rules.AvailableRetention);
                    staged = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
                    return staged ? new object() : null;
                }, token);
            return result.Status;
        }
        catch (Exception) when (staged && !token.IsCancellationRequested)
        {
            throw new EvidencePublicationUncertainException();
        }
    }

    public async Task DiscardPendingAsync(CaseEvidenceReference reference, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = ForReference("""
            SELECT 1 FROM case_data.evidence WHERE case_id = @case AND evidence_id = @evidence
                AND state = 'pending' AND NOT on_hold FOR UPDATE
            """, transaction, reference);
        if (await command.ExecuteScalarAsync(token) is not null)
        {
            await DeleteLockedAsync(transaction, reference, token);
        }
        await transaction.CommitAsync(token);
    }

    public async Task<bool> ReconcileOneAsync(CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = new NpgsqlCommand("""
            SELECT case_id, evidence_id FROM case_data.evidence
            WHERE NOT on_hold AND ((state = 'pending' AND pending_until <= clock_timestamp())
                OR (state = 'available' AND retain_until <= clock_timestamp()))
            ORDER BY COALESCE(retain_until, pending_until), case_id, evidence_id LIMIT 1 FOR UPDATE SKIP LOCKED
            """, connection, transaction);
        CaseEvidenceReference reference;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token))
            {
                return false;
            }
            reference = new(reader.GetGuid(0), reader.GetGuid(1));
        }
        await DeleteLockedAsync(transaction, reference, token);
        await transaction.CommitAsync(token);
        return true;
    }

    internal static async Task<bool> IsAvailableAsync(NpgsqlTransaction transaction, CaseEvidenceReference reference,
        CancellationToken token)
    {
        await using var command = ForReference("""
            SELECT 1 FROM case_data.evidence WHERE case_id = @case AND evidence_id = @evidence
                AND state = 'available' AND retain_until > clock_timestamp()
            """, transaction, reference);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    internal static async Task<IReadOnlyList<EvidenceMetadata>> ListAsync(NpgsqlTransaction transaction, Guid caseId,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT evidence_id, media_type, byte_count, available_at FROM case_data.evidence
            WHERE case_id = @case AND state = 'available' AND retain_until > clock_timestamp()
            ORDER BY available_at, evidence_id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case", caseId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var evidence = new List<EvidenceMetadata>();
        while (await reader.ReadAsync(token))
        {
            evidence.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetFieldValue<DateTimeOffset>(3)));
        }
        return evidence;
    }

    private async Task DeleteLockedAsync(NpgsqlTransaction transaction, CaseEvidenceReference reference, CancellationToken token)
    {
        await objects.DeleteIfPresentAsync(reference, token);
        await using var command = ForReference("""
            DELETE FROM case_data.evidence WHERE case_id = @case AND evidence_id = @evidence
            """, transaction, reference);
        await command.ExecuteNonQueryAsync(token);
    }

    private static NpgsqlCommand ForReference(string sql, NpgsqlTransaction transaction, CaseEvidenceReference reference)
    {
        var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case", reference.CaseId);
        command.Parameters.AddWithValue("evidence", reference.EvidenceId);
        return command;
    }
}
