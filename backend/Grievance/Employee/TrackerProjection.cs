using System.Text.Json.Serialization;
using HRConnect.Grievance.Cases;
using Npgsql;

namespace HRConnect.Grievance.Employee
{
    public sealed record TrackerSummary(Guid CaseId, string CategoryId, string Status, string Mode,
        DateTimeOffset SubmittedAt);

    public sealed record TrackerMilestones(DateTimeOffset SubmittedAt, DateTimeOffset? AcknowledgedAt,
        DateTimeOffset? ClosedAt);

    public sealed record TrackerDetail(Guid CaseId, string CategoryId, string Status, string Mode,
        DateTimeOffset SubmittedAt, TrackerMilestones Milestones, IReadOnlyList<CaseMessage> Messages, bool CanCompose,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClosureGuidance);

    internal sealed class TrackerProjection(ICaseStore store, IEmployeeCaseIdentity identity)
    {
        public async Task<IReadOnlyList<TrackerSummary>?> ListAsync(HttpContext context, CancellationToken token)
        {
            if (context.User.Identity?.IsAuthenticated != true || await identity.ListOwnedAsync(context, token) is not { } owned)
            {
                return null;
            }

            var cases = await store.ListAsync(owned, token);
            return cases.Select(item => new TrackerSummary(item.CaseId, item.CategoryId, item.Status,
                item.Mode, item.SubmittedAt)).ToArray();
        }

        public async Task<TrackerDetail?> ReadAsync(HttpContext context, Guid caseId, CancellationToken token) =>
            await OwnsAsync(context, caseId, token) ? await store.ReadTrackerAsync(caseId, token) : null;

        public Task<bool> OwnsAsync(HttpContext context, Guid caseId, CancellationToken token) =>
            context.User.Identity?.IsAuthenticated == true ? identity.OwnsAsync(context, caseId, token) : Task.FromResult(false);
    }
}

namespace HRConnect.Grievance.Cases
{
    using Employee;

    internal sealed partial class PostgresCaseStore
    {
        public async Task<TrackerDetail?> ReadTrackerAsync(Guid caseId, CancellationToken token)
        {
            await using var connection = await dataSource.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            await using var command = new NpgsqlCommand("""
                SELECT category_id, employee_status, mode, submitted_at, acknowledged_at, closed_at,
                    CASE WHEN closed_at IS NOT NULL THEN employee_guidance END
                FROM case_data.case_record WHERE case_id = @case_id AND committed_at IS NOT NULL
                """, connection, transaction);
            command.Parameters.AddWithValue("case_id", caseId);
            TrackerDetail detail;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) return null;
                var submittedAt = reader.GetFieldValue<DateTimeOffset>(3);
                var closedAt = Optional<DateTimeOffset>(reader, 5);
                detail = new(caseId, reader.GetString(0), reader.GetString(1), reader.GetString(2), submittedAt,
                    new(submittedAt, Optional<DateTimeOffset>(reader, 4), closedAt), [], closedAt is null, Text(reader, 6));
            }

            var messages = await CaseMessages.ReadAsync(transaction, caseId, CaseMessages.EmployeeView, token);
            await transaction.CommitAsync(token);
            return detail with { Messages = messages };
        }
    }
}
