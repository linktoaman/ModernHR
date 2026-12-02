using Npgsql;

namespace HRConnect.Grievance.Oversight;

internal sealed record ResolutionTarget(string Tier, DateTimeOffset DueAt);

internal sealed record ReportingFact(string CategoryId, string WorkflowPolicyVersion,
    DateTimeOffset AcknowledgmentDueAt, DateTimeOffset? AcknowledgedAt, ResolutionTarget? ResolutionTarget,
    DateTimeOffset? ResolvedAt);

internal interface IReportingFacts
{
    Task<IReadOnlyList<ReportingFact>> ReadAsync(ReportingPolicy policy, CancellationToken token);
}

internal sealed class PublicationReportingFacts(NpgsqlTransaction snapshot) : IReportingFacts
{
    public async Task<IReadOnlyList<ReportingFact>> ReadAsync(ReportingPolicy policy, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT submission.case_id, fact.category_id, submission.workflow_policy_version,
                submission.acknowledgment_due_at, milestone.kind, milestone.occurred_at,
                milestone.complexity, milestone.resolution_due_at
            FROM case_publication_input.timing_event AS submission
            JOIN case_publication_input.timing_fact AS fact ON fact.case_id = submission.case_id
            LEFT JOIN case_publication_input.timing_event AS milestone ON milestone.case_id = submission.case_id
                AND milestone.kind IN ('Acknowledged', 'Classified', 'Reassigned', 'Resolved')
                AND milestone.occurred_at >= submission.occurred_at AND milestone.occurred_at <= @as_of
            WHERE submission.kind = 'Submitted' AND submission.occurred_at >= @start
                AND submission.occurred_at < @end AND fact.category_id = ANY(@categories)
            ORDER BY submission.case_id, milestone.case_revision
            """, snapshot.Connection, snapshot);
        command.Parameters.AddWithValue("start", policy.StartsAt.ToUniversalTime());
        command.Parameters.AddWithValue("end", policy.EndsBefore.ToUniversalTime());
        command.Parameters.AddWithValue("as_of", policy.AsOf.ToUniversalTime());
        command.Parameters.AddWithValue("categories", policy.CategoryIds.ToArray());

        await using var reader = await command.ExecuteReaderAsync(token);
        var facts = new List<ReportingFact>();
        Guid? caseKey = null;
        ReportingFact? fact = null;
        while (await reader.ReadAsync(token))
        {
            var rowKey = reader.GetGuid(0);
            if (rowKey != caseKey)
            {
                if (fact is not null)
                {
                    facts.Add(fact);
                }
                caseKey = rowKey;
                fact = new(reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3),
                    null, null, null);
            }

            if (!reader.IsDBNull(4))
            {
                var kind = reader.GetString(4);
                var at = reader.GetFieldValue<DateTimeOffset>(5);
                var target = (kind is "Classified" or "Reassigned") && !reader.IsDBNull(6) && !reader.IsDBNull(7)
                    ? new ResolutionTarget(reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7)) : null;
                fact = ApplyMilestone(fact!, kind, at, target, policy.Classification);
            }
        }

        if (fact is not null)
        {
            facts.Add(fact);
        }
        return facts;
    }

    internal static ReportingFact ApplyMilestone(ReportingFact fact, string kind, DateTimeOffset occurredAt,
        ResolutionTarget? target, ClassificationBasis classification) => kind switch
    {
        "Acknowledged" => fact with { AcknowledgedAt = occurredAt },
        "Resolved" => fact with { ResolvedAt = occurredAt },
        "Classified" or "Reassigned" when target is not null && fact.ResolvedAt is null
            && (classification == ClassificationBasis.EffectiveAtOutcome
                || (kind == "Classified" && fact.ResolutionTarget is null)) => fact with { ResolutionTarget = target },
        _ => fact
    };
}
