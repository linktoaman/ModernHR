using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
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

internal sealed class PostgresCaseStore(NpgsqlDataSource dataSource, DeadlinePolicy deadlines, StaffAccess? staffAccess = null)
    : ICaseStore, ICaseEvidenceAccess, IRestrictedAudit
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
        var timing = deadlines.Start(new(submittedAt, policyVersion, decision.CategoryId, decision.Mode.Id));
        await using var command = dataSource.CreateCommand("""
            INSERT INTO case_data.case_record (case_id, retry_key, fingerprint, submitted_at, policy_version,
                policy_stamp, mode, named, category_id, answers, flags, conflict, suggested_route, planned_queue,
                planned_grant, employee_status, employee_guidance, workflow_policy_version, measurement_eligible,
                acknowledgment_due_at)
            VALUES (@case_id, @retry_key, @fingerprint, @submitted_at, @policy_version, @policy_stamp, @mode, @named,
                @category_id, @answers, @flags, @conflict, @suggested_route, @planned_queue, @planned_grant, @status,
                @guidance, @version, @eligible, @due)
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
        command.Parameters.AddWithValue("version", timing.PolicyVersion);
        command.Parameters.AddWithValue("eligible", timing.MeasurementEligible);
        command.Parameters.AddWithValue("due", timing.AcknowledgmentDueAt);
        await command.ExecuteNonQueryAsync(token);

        return await FindRetryAsync(retryKey, token) ?? throw new InvalidOperationException("Case reservation unavailable.");
    }

    public async Task ActivateAsync(Guid caseId, ReporterLink link, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var lookup = new NpgsqlCommand("""
            SELECT submitted_at, policy_version, category_id, mode,
                workflow_policy_version, measurement_eligible, acknowledgment_due_at, acknowledged_at, complexity,
                resolution_due_at, resolved_at, closed_at
            FROM case_data.case_record
            WHERE case_id = @case_id AND committed_at IS NULL FOR UPDATE
            """, connection, transaction);
        lookup.Parameters.AddWithValue("case_id", caseId);
        WorkflowSubmission submission;
        TimingFacts? timing;
        await using (var reader = await lookup.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token))
            {
                return;
            }
            submission = ReadSubmission(reader, 0);
            timing = ReadTiming(reader, 4);
        }

        if (timing is null)
        {
            throw new WorkflowPolicyUnavailableException();
        }
        await using var command = new NpgsqlCommand("""
            UPDATE case_data.case_record
            SET reporter_reference = @reference, named_label = @label, current_queue = planned_queue,
                current_grant = planned_grant, committed_at = clock_timestamp()
            WHERE case_id = @case_id AND committed_at IS NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("reference", link.ReporterReference);
        command.Parameters.AddWithValue("label", NpgsqlDbType.Text, (object?)link.NamedLabel ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(token);
        await AppendWorkflowEventAsync(transaction, caseId, 0, WorkflowEvent.Record(WorkflowEventKind.Submitted,
            submission.SubmittedAt, timing), token);
        await transaction.CommitAsync(token);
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

    public async Task<StaffQueuePage?> StaffQueueAsync(Guid? reference, bool closed, string? search, int offset,
        int limit, CancellationToken token)
    {
        var access = StaffAccessPolicy;
        var actor = await access.ResolveAsync(reference, token);
        var permission = StaffPermission.Read | (search is null ? 0 : StaffPermission.Search);
        if (actor?.Has(permission) != true)
        {
            await AuditAsync(reference, null, "queue_read", AuditResult.Denied, token);
            return null;
        }

        await using var command = dataSource.CreateCommand("""
            WITH authorized AS MATERIALIZED (
                SELECT case_id, current_queue, owner_reference, category_id, staff_priority, submitted_at, staff_revision,
                    workflow_policy_version, measurement_eligible, acknowledgment_due_at, acknowledged_at, complexity,
                    resolution_due_at, resolved_at, closed_at
                FROM case_data.case_record
                WHERE committed_at IS NOT NULL AND (closed_at IS NOT NULL) = @closed
                    AND (current_queue, current_grant) IN (SELECT * FROM unnest(@queues, @approved_grants))
                    AND (current_grant = ANY(@actor_grants) OR @actor = ANY(explicit_staff))
                    AND (NOT conflict OR (current_queue = @independent_queue AND current_grant = @independent_grant
                        AND @independent_grant = ANY(@actor_grants) AND NOT (@ordinary_grants && @actor_grants)
                        AND (former_grant IS NULL OR NOT former_grant = ANY(@actor_grants))
                        AND NOT @actor = ANY(former_staff)))
            ), matched AS MATERIALIZED (
                SELECT * FROM authorized WHERE @search IS NULL OR case_id::text = lower(@search)
                    OR strpos(lower(category_id), lower(@search)) > 0
            ), page AS (
                SELECT * FROM matched ORDER BY submitted_at DESC, case_id OFFSET @offset LIMIT @limit
            )
            SELECT totals.total, page.* FROM (SELECT count(*) AS total FROM matched) AS totals
                LEFT JOIN page ON TRUE ORDER BY page.submitted_at DESC, page.case_id
            """);
        command.Parameters.AddWithValue("closed", closed);
        command.Parameters.AddWithValue("queues", access.Queues.Select(queue => queue.Queue).ToArray());
        command.Parameters.AddWithValue("approved_grants", access.Queues.Select(queue => queue.Grant).ToArray());
        command.Parameters.AddWithValue("actor_grants", actor.Membership.QueueGrants);
        command.Parameters.AddWithValue("actor", actor.Reference);
        command.Parameters.AddWithValue("independent_queue", access.Independent.Queue);
        command.Parameters.AddWithValue("independent_grant", access.Independent.Grant);
        command.Parameters.AddWithValue("ordinary_grants", access.OrdinaryIntakeGrants);
        command.Parameters.AddWithValue("search", NpgsqlDbType.Text, (object?)search ?? DBNull.Value);
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);
        long total = 0;
        var now = deadlines.Now;
        List<StaffQueueItem> items = [];
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                total = reader.GetInt64(0);
                if (!reader.IsDBNull(1))
                {
                    items.Add(new(reader.GetGuid(1), reader.GetString(2), Optional<Guid>(reader, 3), reader.GetString(4),
                        Text(reader, 5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetInt64(7),
                        ReadTiming(reader, 8) is { } timing ? DeadlinePolicy.Project(timing, now) : null));
                }
            }
        }

        await AuditAsync(actor.Reference, null, "queue_read", AuditResult.Allowed, token);
        return new(total, items);
    }

    public Task<StaffDetail?> StaffDetailAsync(Guid? reference, Guid caseId, CancellationToken token) =>
        GuardStaffReadAsync(reference, caseId, StaffPermission.Read, "case_read",
            async (scope, actor, transaction, cancellationToken) =>
            {
                await using var command = new NpgsqlCommand("""
                    SELECT category_id, mode, submitted_at, suggested_route, flags, answers,
                        CASE WHEN named AND @named_permission THEN named_label END,
                        CASE WHEN @resolution_permission THEN internal_resolution END,
                        workflow_policy_version, measurement_eligible, acknowledgment_due_at, acknowledged_at, complexity,
                        resolution_due_at, resolved_at, closed_at
                    FROM case_data.case_record WHERE case_id = @case_id
                    """, transaction.Connection, transaction);
                command.Parameters.AddWithValue("case_id", caseId);
                command.Parameters.AddWithValue("named_permission", actor.Has(StaffPermission.ReadNamedReporter));
                command.Parameters.AddWithValue("resolution_permission", actor.Has(StaffPermission.ReadResolution));
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken)
                    ? new StaffDetail(caseId, scope.Queue.Queue, scope.Owner, scope.Priority, scope.Revision, scope.Closed,
                        scope.Conflict, reader.GetString(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2),
                        Text(reader, 3), reader.GetFieldValue<string[]>(4),
                        JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(5))!, Text(reader, 6),
                        ReadTiming(reader, 8) is { } timing ? DeadlinePolicy.Project(timing, deadlines.Now) : null,
                        Text(reader, 7))
                    : null;
            }, token);

    internal async Task<TProjection?> GuardStaffReadAsync<TProjection>(Guid? reference, Guid caseId,
        StaffPermission permission, string auditAction,
        Func<StaffCaseScope, StaffActor, NpgsqlTransaction, CancellationToken, Task<TProjection?>> project,
        CancellationToken token) where TProjection : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var scope = await LockStaffScopeAsync(connection, transaction, caseId, write: false, token);
        var actor = await StaffAccessPolicy.ResolveAsync(reference, token);
        var allowed = scope is not null && actor is not null
            && StaffAccessPolicy.Allows(actor, scope, StaffPermission.Read | permission);
        var projection = allowed ? await project(scope!, actor!, transaction, token) : null;
        await AuditAsync(reference, allowed ? caseId : null, auditAction,
            allowed ? AuditResult.Allowed : AuditResult.Denied, token, connection, transaction);
        await transaction.CommitAsync(token);
        return projection;
    }

    public async Task<StaffActionResult> ApplyStaffActionAsync(Guid? reference, Guid caseId, StaffActionRequest request,
        CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var locked = await LockStaffCaseAsync(connection, transaction, caseId, write: true, token);
        var access = StaffAccessPolicy;
        var actor = await access.ResolveAsync(reference, token);
        var permission = StaffActionsApi.Permission(request.Action);
        var current = locked?.Scope;
        if (current is null || actor is null || !access.Allows(actor, current, StaffPermission.Read)
            || (permission is { } required && !access.Allows(actor, current, required)))
        {
            return await FinishAsync(StaffActionStatus.Unavailable);
        }
        if (permission is null || request.ExpectedRevision is null or < 0 || request.RetryToken is null
            || request.RetryToken == Guid.Empty)
        {
            return await FinishAsync(StaffActionStatus.Invalid);
        }

        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request));
        await using (var retry = new NpgsqlCommand("""
            SELECT fingerprint FROM case_data.staff_action_retry
            WHERE case_id = @case_id AND actor_reference = @actor AND retry_token = @retry
            """, connection, transaction))
        {
            AddRetryParameters(retry, caseId, actor.Reference, request.RetryToken.Value);
            if (await retry.ExecuteScalarAsync(token) is byte[] previous)
            {
                return await FinishAsync(previous.AsSpan().SequenceEqual(fingerprint)
                    ? StaffActionStatus.Applied : StaffActionStatus.RetryConflict);
            }
        }
        if (!WorkflowEvents.CanWrite(current.Closed, current.Revision, request.ExpectedRevision))
        {
            return await FinishAsync(StaffActionStatus.Stale);
        }

        var owner = request.Owner is { } ownerReference && ownerReference != Guid.Empty
            && request.Action is "assign" or "reportConflict" ? await access.ResolveAsync(ownerReference, token) : null;
        var workflowCommand = StaffActionsApi.ParseWorkflow(request);
        var timing = locked!.Timing;
        var now = deadlines.Now;
        WorkflowChange? workflow = null;
        StaffCaseScope next;
        if (workflowCommand is not null)
        {
            if (timing is null)
            {
                throw new WorkflowPolicyUnavailableException();
            }
            if ((workflowCommand is AcknowledgeCase && timing.AcknowledgedAt is not null)
                || (workflowCommand is ClassifyCase classification && classification.Complexity == timing.Complexity))
            {
                return await FinishAsync(StaffActionStatus.Stale);
            }
            workflow = WorkflowEvents.Apply(workflowCommand, locked.Submission, timing, deadlines, now);
            if (workflow is null)
            {
                return await FinishAsync(StaffActionStatus.Invalid);
            }
            next = current with { Revision = current.Revision + 1, Closed = workflow.Facts.ClosedAt is not null };
        }
        else if (Triage.Plan(access, actor, current, request, locked.SuggestedRoute, owner) is { } triaged)
        {
            next = triaged;
            var routingChanged = next.Queue != current.Queue;
            var ownerChanged = next.Owner != current.Owner;
            if (timing is not null && (routingChanged || ownerChanged))
            {
                var reassigned = timing.Complexity is { } complexity
                    ? deadlines.RecomputeResolution(locked.Submission, timing, complexity, now, routingChanged, ownerChanged)
                    : timing;
                workflow = new(reassigned, [WorkflowEvent.Record(WorkflowEventKind.Reassigned, now, reassigned)]);
            }
        }
        else
        {
            return await FinishAsync(StaffActionStatus.Invalid);
        }
        timing = workflow?.Facts ?? timing;

        await using (var update = new NpgsqlCommand("""
            UPDATE case_data.case_record SET current_queue = @queue, current_grant = @grant, owner_reference = @owner,
                conflict = @conflict, former_grant = @former_grant, explicit_staff = @explicit_staff,
                former_staff = @former_staff, staff_priority = @priority, staff_revision = @next_revision,
                acknowledged_at = @acknowledged_at, complexity = @complexity, resolution_due_at = @resolution_due_at,
                resolved_at = @resolved_at, closed_at = @closed_at, internal_resolution = @internal_resolution,
                employee_status = COALESCE(@employee_status, employee_status),
                employee_guidance = COALESCE(@employee_guidance, employee_guidance)
            WHERE case_id = @case_id AND staff_revision = @revision AND closed_at IS NULL
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("case_id", caseId);
            update.Parameters.AddWithValue("queue", next.Queue.Queue);
            update.Parameters.AddWithValue("grant", next.Queue.Grant);
            update.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, (object?)next.Owner ?? DBNull.Value);
            update.Parameters.AddWithValue("conflict", next.Conflict);
            update.Parameters.AddWithValue("former_grant", NpgsqlDbType.Text, (object?)next.FormerGrant ?? DBNull.Value);
            update.Parameters.AddWithValue("explicit_staff", next.ExplicitStaff);
            update.Parameters.AddWithValue("former_staff", next.FormerStaff);
            update.Parameters.AddWithValue("priority", NpgsqlDbType.Text, (object?)next.Priority ?? DBNull.Value);
            update.Parameters.AddWithValue("next_revision", next.Revision);
            update.Parameters.AddWithValue("revision", request.ExpectedRevision.Value);
            AddNullable(update, "acknowledged_at", NpgsqlDbType.TimestampTz, timing?.AcknowledgedAt);
            AddNullable(update, "complexity", NpgsqlDbType.Text, timing?.Complexity);
            AddNullable(update, "resolution_due_at", NpgsqlDbType.TimestampTz, timing?.ResolutionDueAt);
            AddNullable(update, "resolved_at", NpgsqlDbType.TimestampTz, timing?.ResolvedAt);
            AddNullable(update, "closed_at", NpgsqlDbType.TimestampTz, timing?.ClosedAt);
            AddNullable(update, "internal_resolution", NpgsqlDbType.Text, workflow?.InternalResolution);
            AddNullable(update, "employee_status", NpgsqlDbType.Text, workflow?.EmployeeStatus?.Status);
            AddNullable(update, "employee_guidance", NpgsqlDbType.Text, workflow?.EmployeeStatus?.Guidance);
            if (await update.ExecuteNonQueryAsync(token) != 1)
            {
                return await FinishAsync(StaffActionStatus.Stale);
            }
        }

        foreach (var entry in workflow?.Events ?? [])
        {
            await AppendWorkflowEventAsync(transaction, caseId, next.Revision, entry, token);
        }

        await using (var retry = new NpgsqlCommand("""
            INSERT INTO case_data.staff_action_retry (case_id, actor_reference, retry_token, fingerprint)
                VALUES (@case_id, @actor, @retry, @fingerprint)
            """, connection, transaction))
        {
            AddRetryParameters(retry, caseId, actor.Reference, request.RetryToken.Value);
            retry.Parameters.AddWithValue("fingerprint", fingerprint);
            await retry.ExecuteNonQueryAsync(token);
        }
        if (owner is not null)
        {
            owner = await access.ResolveAsync(owner.Reference, token);
        }
        actor = await access.ResolveAsync(reference, token);
        var stillAllowed = actor is not null && access.Allows(actor, current, permission.Value | StaffPermission.Read);
        if (!stillAllowed || (workflowCommand is null
            && Triage.Plan(access, actor!, current, request, locked.SuggestedRoute, owner) is null))
        {
            await transaction.RollbackAsync(token);
            await AuditAsync(reference, stillAllowed ? caseId : null, "case_action",
                stillAllowed ? AuditResult.Failed : AuditResult.Denied, token);
            return new(stillAllowed ? StaffActionStatus.Invalid : StaffActionStatus.Unavailable);
        }
        var assignment = access.Allows(actor!, next, StaffPermission.Read)
            ? new StaffAssignment(caseId, next.Queue.Queue, next.Owner, next.Priority, next.Revision, next.Closed,
                timing is not null ? DeadlinePolicy.Project(timing, now) : null) : null;
        return await FinishAsync(StaffActionStatus.Applied, request.Action, assignment);

        async Task<StaffActionResult> FinishAsync(StaffActionStatus status, string? committedAction = null,
            StaffAssignment? assignment = null)
        {
            await AuditAsync(reference, status == StaffActionStatus.Unavailable ? null : caseId,
                committedAction ?? "case_action", status switch
                {
                    StaffActionStatus.Applied => AuditResult.Allowed,
                    StaffActionStatus.Unavailable => AuditResult.Denied,
                    _ => AuditResult.Failed
                }, token, connection, transaction);
            await transaction.CommitAsync(token);
            return new(status, assignment);
        }
    }

    public async Task<IResult> GuardEvidenceUploadAsync(Guid? reference, Guid caseId, HttpRequest request,
        IStaffEvidenceUpload? upload, CancellationToken token)
    {
        var result = await GuardStaffWriteAsync(reference, caseId, StaffPermission.WriteEvidence, "evidence_upload",
            expectedRevision: null, async (transaction, cancellationToken) =>
            {
                if (upload is null)
                {
                    return null;
                }
                var staged = await upload.StageAsync(caseId, request, transaction, cancellationToken);
                return staged is { EvidenceId: var evidenceId, Status: StaffEvidenceStatus.Pending or StaffEvidenceStatus.Available }
                    && evidenceId != Guid.Empty ? staged : null;
            }, token);

        return result.Status switch
        {
            StaffActionStatus.Applied => Results.Accepted(value: new
            {
                result.Receipt!.EvidenceId, Status = result.Receipt.Status.ToString().ToLowerInvariant()
            }),
            StaffActionStatus.Unavailable => ApiErrors.CaseUnavailable(),
            StaffActionStatus.Stale => Results.Conflict(new ApiError("case_revision_conflict")),
            _ => Results.Json(new ApiError("evidence_unavailable"), statusCode: 503)
        };
    }

    internal async Task<(StaffActionStatus Status, TReceipt? Receipt)> GuardStaffWriteAsync<TReceipt>(Guid? reference,
        Guid caseId, StaffPermission permission, string auditAction, long? expectedRevision,
        Func<NpgsqlTransaction, CancellationToken, Task<TReceipt?>> stage, CancellationToken token) where TReceipt : class
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var scope = await LockStaffScopeAsync(connection, transaction, caseId, write: true, token);
        permission |= StaffPermission.Read;
        if (!await StillAllowedAsync())
        {
            await AuditAsync(reference, null, auditAction, AuditResult.Denied, token, connection, transaction);
            await transaction.CommitAsync(token);
            return (StaffActionStatus.Unavailable, null);
        }
        if (!WorkflowEvents.CanWrite(scope!.Closed, scope.Revision, expectedRevision))
        {
            await AuditAsync(reference, caseId, auditAction, AuditResult.Failed, token, connection, transaction);
            await transaction.CommitAsync(token);
            return (StaffActionStatus.Stale, null);
        }

        var receipt = await stage(transaction, token);
        if (!await StillAllowedAsync())
        {
            await transaction.RollbackAsync(token);
            await AuditAsync(reference, null, auditAction, AuditResult.Denied, token);
            return (StaffActionStatus.Unavailable, null);
        }
        if (receipt is null)
        {
            await transaction.RollbackAsync(token);
            await AuditAsync(reference, caseId, auditAction, AuditResult.Failed, token);
            return (StaffActionStatus.Invalid, null);
        }

        if (!await AdvanceOpenRevisionAsync(transaction, caseId, scope.Revision, token))
        {
            return (StaffActionStatus.Stale, null);
        }

        await AuditAsync(reference, caseId, auditAction, AuditResult.Allowed, token, connection, transaction);
        await transaction.CommitAsync(token);
        return (StaffActionStatus.Applied, receipt);

        async ValueTask<bool> StillAllowedAsync() =>
            scope is not null && await StaffAccessPolicy.ResolveAsync(reference, token) is { } actor
            && StaffAccessPolicy.Allows(actor, scope, permission);
    }

    internal async Task<(StaffActionStatus Status, TReceipt? Receipt)> GuardEmployeeMessageWriteAsync<TReceipt>(
        Guid caseId, Func<CancellationToken, Task<bool>> ownsCase,
        Func<NpgsqlTransaction, CancellationToken, Task<TReceipt?>> stage, CancellationToken token) where TReceipt : class
    {
        if (!await ownsCase(token))
        {
            return (StaffActionStatus.Unavailable, null);
        }

        await using var connection = await dataSource.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var scope = await LockStaffScopeAsync(connection, transaction, caseId, write: true, token);
        if (scope is null || !await ownsCase(token))
        {
            return (StaffActionStatus.Unavailable, null);
        }
        if (!WorkflowEvents.CanWrite(scope.Closed, scope.Revision, expectedRevision: null))
        {
            return (StaffActionStatus.Stale, null);
        }

        var receipt = await stage(transaction, token);
        if (!await ownsCase(token))
        {
            return (StaffActionStatus.Unavailable, null);
        }
        if (receipt is null)
        {
            return (StaffActionStatus.Invalid, null);
        }
        if (!await AdvanceOpenRevisionAsync(transaction, caseId, scope.Revision, token))
        {
            return (StaffActionStatus.Stale, null);
        }

        await transaction.CommitAsync(token);
        return (StaffActionStatus.Applied, receipt);
    }

    private static async Task<bool> AdvanceOpenRevisionAsync(NpgsqlTransaction transaction, Guid caseId, long revision,
        CancellationToken token)
    {
        await using var advance = new NpgsqlCommand("""
            UPDATE case_data.case_record SET staff_revision = staff_revision + 1
            WHERE case_id = @case_id AND staff_revision = @revision AND closed_at IS NULL
            """, transaction.Connection, transaction);
        advance.Parameters.AddWithValue("case_id", caseId);
        advance.Parameters.AddWithValue("revision", revision);
        return await advance.ExecuteNonQueryAsync(token) == 1;
    }

    public async ValueTask<bool> CanReadAsync(ClaimsPrincipal actor, CaseEvidenceReference reference,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var scope = await LockStaffScopeAsync(connection, transaction, reference.CaseId, write: false, cancellationToken);
        var membership = await StaffAccessPolicy.ResolveAsync(StaffAccess.ActorReference(actor), cancellationToken);
        return scope is not null && membership is not null
            && StaffAccessPolicy.Allows(membership, scope, StaffPermission.Read | StaffPermission.ReadEvidence);
    }

    public async ValueTask AppendAsync(RestrictedAuditEvent entry, CancellationToken cancellationToken) =>
        await AuditAsync(entry.ActorReference, entry.Result == AuditResult.Allowed ? entry.ResourceReference : null,
            entry.Action.ToString(), entry.Result, cancellationToken);

    private StaffAccess StaffAccessPolicy => staffAccess ?? throw new InvalidOperationException("Staff access unavailable.");

    private static async Task<StaffCaseScope?> LockStaffScopeAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid caseId, bool write, CancellationToken token) =>
        (await LockStaffCaseAsync(connection, transaction, caseId, write, token))?.Scope;

    private static async Task<LockedStaffCase?> LockStaffCaseAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid caseId, bool write, CancellationToken token)
    {
        const string query = """
            SELECT current_queue, current_grant, owner_reference, conflict, former_grant, explicit_staff,
                former_staff, staff_priority, staff_revision, closed_at IS NOT NULL, suggested_route,
                submitted_at, policy_version, category_id, mode,
                workflow_policy_version, measurement_eligible, acknowledgment_due_at, acknowledged_at, complexity,
                resolution_due_at, resolved_at, closed_at
            FROM case_data.case_record WHERE case_id = @case_id AND committed_at IS NOT NULL
            """;
        await using var command = new NpgsqlCommand(query + (write ? " FOR UPDATE" : " FOR SHARE"), connection, transaction);
        command.Parameters.AddWithValue("case_id", caseId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(new(new(reader.GetString(0), reader.GetString(1)),
            Optional<Guid>(reader, 2), reader.GetBoolean(3), Text(reader, 4), reader.GetFieldValue<Guid[]>(5),
            reader.GetFieldValue<Guid[]>(6), Text(reader, 7), reader.GetInt64(8), reader.GetBoolean(9)), Text(reader, 10),
            ReadSubmission(reader, 11), ReadTiming(reader, 15)) : null;
    }

    private static WorkflowSubmission ReadSubmission(NpgsqlDataReader reader, int start) =>
        new(reader.GetFieldValue<DateTimeOffset>(start), reader.GetString(start + 1), reader.GetString(start + 2),
            reader.GetString(start + 3));

    private static TimingFacts? ReadTiming(NpgsqlDataReader reader, int start) => reader.IsDBNull(start) ? null
        : new(reader.GetString(start), reader.GetBoolean(start + 1), reader.GetFieldValue<DateTimeOffset>(start + 2),
            Optional<DateTimeOffset>(reader, start + 3), Text(reader, start + 4),
            Optional<DateTimeOffset>(reader, start + 5), Optional<DateTimeOffset>(reader, start + 6),
            Optional<DateTimeOffset>(reader, start + 7));

    private static async Task AppendWorkflowEventAsync(NpgsqlTransaction transaction, Guid caseId, long revision,
        WorkflowEvent entry, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO case_data.workflow_event (event_id, case_id, case_revision, kind, occurred_at, workflow_policy_version,
                measurement_eligible, acknowledgment_due_at, complexity, resolution_due_at)
            VALUES (@event_id, @case_id, @revision, @kind, @at, @version, @eligible, @ack_due, @complexity, @resolution_due)
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("event_id", entry.EventId);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("kind", entry.Kind.ToString());
        command.Parameters.AddWithValue("at", entry.OccurredAt);
        command.Parameters.AddWithValue("version", entry.Facts.PolicyVersion);
        command.Parameters.AddWithValue("eligible", entry.Facts.MeasurementEligible);
        command.Parameters.AddWithValue("ack_due", entry.Facts.AcknowledgmentDueAt);
        AddNullable(command, "complexity", NpgsqlDbType.Text, entry.Facts.Complexity);
        AddNullable(command, "resolution_due", NpgsqlDbType.TimestampTz, entry.Facts.ResolutionDueAt);
        await command.ExecuteNonQueryAsync(token);
    }

    private static void AddNullable(NpgsqlCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.AddWithValue(name, type, value ?? DBNull.Value);

    private async Task AuditAsync(Guid? actor, Guid? resource, string action, AuditResult result, CancellationToken token,
        NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null)
    {
        const string query = """
            INSERT INTO case_audit.staff_event (actor_reference, resource_reference, action, result)
            VALUES (@actor, @resource, @action, @result)
            """;
        await using var command = connection is null ? dataSource.CreateCommand(query)
            : new NpgsqlCommand(query, connection, transaction);
        command.Parameters.AddWithValue("actor", NpgsqlDbType.Uuid, (object?)actor ?? DBNull.Value);
        command.Parameters.AddWithValue("resource", NpgsqlDbType.Uuid, (object?)resource ?? DBNull.Value);
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("result", result.ToString());
        await command.ExecuteNonQueryAsync(token);
    }

    private static void AddRetryParameters(NpgsqlCommand command, Guid caseId, Guid actor, Guid retry)
    {
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("retry", retry);
    }

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static TValue? Optional<TValue>(NpgsqlDataReader reader, int ordinal) where TValue : struct =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<TValue>(ordinal);

    private sealed record LockedStaffCase(StaffCaseScope Scope, string? SuggestedRoute, WorkflowSubmission Submission,
        TimingFacts? Timing);
}
