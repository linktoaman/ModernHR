namespace HRConnect.Grievance.Cases;

internal enum WorkflowEventKind { Submitted, Acknowledged, Classified, Reassigned, Resolved, Closed }

internal sealed record WorkflowEvent(Guid EventId, WorkflowEventKind Kind, DateTimeOffset OccurredAt,
    TimingFacts Facts)
{
    public static WorkflowEvent Record(WorkflowEventKind kind, DateTimeOffset at, TimingFacts facts) =>
        new(Guid.NewGuid(), kind, at, facts);
}

internal sealed record WorkflowChange(TimingFacts Facts, WorkflowEvent[] Events, string? InternalResolution = null,
    ClosedEmployeeStatus? EmployeeStatus = null);

internal static class WorkflowEvents
{
    public static bool CanWrite(bool closed, long revision, long? expectedRevision) =>
        !closed && (expectedRevision is null || expectedRevision == revision);

    public static WorkflowChange? Apply(WorkflowCommand command, WorkflowSubmission submission, TimingFacts facts,
        DeadlinePolicy policy, DateTimeOffset at)
    {
        if (facts.ClosedAt is not null)
        {
            return null;
        }

        switch (command)
        {
            case AcknowledgeCase when facts.AcknowledgedAt is null:
                var acknowledged = facts with { AcknowledgedAt = at };
                return new(acknowledged, [WorkflowEvent.Record(WorkflowEventKind.Acknowledged, at, acknowledged)]);
            case ClassifyCase classification when classification.Complexity != facts.Complexity
                && policy.Rules(facts).SupportsComplexity(classification.Complexity):
                var classified = policy.RecomputeResolution(submission, facts, classification.Complexity, at);
                return new(classified, [WorkflowEvent.Record(WorkflowEventKind.Classified, at, classified)]);
            case CloseCase closure when !string.IsNullOrWhiteSpace(closure.InternalResolution):
                var status = policy.Rules(facts).ClosedStatus(submission);
                if (status is null || string.IsNullOrWhiteSpace(status.Status) || string.IsNullOrWhiteSpace(status.Guidance))
                {
                    throw new WorkflowPolicyUnavailableException();
                }
                var resolved = facts with { ResolvedAt = at };
                var closed = resolved with { ClosedAt = at };
                return new(closed, [WorkflowEvent.Record(WorkflowEventKind.Resolved, at, resolved),
                    WorkflowEvent.Record(WorkflowEventKind.Closed, at, closed)], closure.InternalResolution, status);
            default:
                return null;
        }
    }
}
