using HRConnect.Grievance.Cases;

internal static class WorkflowTests
{
    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-002 / AC-003: controlled time verifies deadline boundaries, missing complexity and unchanged acknowledgment across tiers.</summary>
    public static void DeadlinesFollowVersionedRules()
    {
        var (clock, policy, submission) = Fixture();
        var initial = policy.Start(submission);
        Check(initial.AcknowledgedAt is null && initial.MeasurementEligible && initial.PolicyVersion == "fixture-v1",
            "Receipt is not acknowledgment; the submission pins measurement eligibility and policy.");
        clock.Now = initial.AcknowledgmentDueAt;
        var boundary = DeadlinePolicy.Project(initial, policy.Now);
        Check(boundary.Acknowledgment == DeadlineFlag.Pending && boundary.Resolution == DeadlineFlag.MissingComplexity,
            "An unclassified case is not on track, and a deadline has not passed at equality.");
        var acknowledged = Apply(new AcknowledgeCase(), initial);
        Check(acknowledged.Events is [{ Kind: WorkflowEventKind.Acknowledged }]
            && DeadlinePolicy.Project(acknowledged.Facts, policy.Now).Acknowledgment == DeadlineFlag.Met,
            "An explicit acknowledgment at its deadline is on time.");
        clock.Now = clock.Now.AddMicroseconds(1);
        Check(DeadlinePolicy.Project(initial, policy.Now).Acknowledgment == DeadlineFlag.Overdue
            && DeadlinePolicy.Project(Apply(new AcknowledgeCase(), initial).Facts, policy.Now).Acknowledgment == DeadlineFlag.Late,
            "An outstanding acknowledgment becomes overdue immediately after the deadline; a later action is late.");
        Check(WorkflowEvents.Apply(new AcknowledgeCase(), submission, acknowledged.Facts, policy, policy.Now) is null,
            "A second acknowledgment cannot overwrite the first.");

        var first = Apply(new ClassifyCase("first"), acknowledged.Facts);
        clock.Now = first.Facts.ResolutionDueAt!.Value;
        Check(DeadlinePolicy.Project(first.Facts, policy.Now).Resolution == DeadlineFlag.Pending,
            "A resolution is not overdue at equality.");
        clock.Now = clock.Now.AddMicroseconds(1);
        Check(DeadlinePolicy.Project(first.Facts, policy.Now).Resolution == DeadlineFlag.Overdue,
            "An unresolved case becomes overdue immediately after its own deadline.");
        var second = Apply(new ClassifyCase("second"), first.Facts);
        Check(first.Events is [{ Kind: WorkflowEventKind.Classified }] && second.Events is [{ Kind: WorkflowEventKind.Classified }]
            && first.Events[0].EventId != second.Events[0].EventId
            && second.Facts.ResolutionDueAt == submission.SubmittedAt.AddHours(12)
            && second.Facts.AcknowledgmentDueAt == initial.AcknowledgmentDueAt
            && second.Facts.AcknowledgedAt == acknowledged.Facts.AcknowledgedAt,
            "Reclassification records history and applies its tier without changing acknowledgment timing.");
        var transferred = policy.RecomputeResolution(submission, second.Facts, "second", policy.Now, ownerChanged: true);
        Check(transferred.ResolutionDueAt == second.Facts.ResolutionDueAt
            && transferred.AcknowledgmentDueAt == initial.AcknowledgmentDueAt,
            "Reassignment applies the pinned policy's preserve-target rule in this fixture.");

        WorkflowChange Apply(WorkflowCommand command, TimingFacts facts) =>
            WorkflowEvents.Apply(command, submission, facts, policy, policy.Now)!;
    }

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-002 / AC-004: closure requires restricted resolution, constructs a separate employee projection, and blocks the shared send predicate.</summary>
    public static void ClosureProducesAnAtomicChangeAndBlocksSend()
    {
        var (clock, policy, submission) = Fixture();
        var initial = policy.Start(submission);
        Check(WorkflowEvents.Apply(new CloseCase("  "), submission, initial, policy, policy.Now) is null,
            "A missing internal resolution must not produce a close transition.");
        Check(StaffActionsApi.ParseWorkflow(new("reopen", 3, Guid.NewGuid())) is null,
            "Reopening is not a supported action.");

        clock.Now = clock.Now.AddHours(1);
        var closed = WorkflowEvents.Apply(new CloseCase("restricted resolution"), submission, initial, policy, policy.Now)!;
        Check(closed.Facts.ClosedAt == policy.Now && closed.Facts.ResolvedAt == policy.Now
            && closed.InternalResolution == "restricted resolution"
            && closed.EmployeeStatus == new ClosedEmployeeStatus("fixture-closed", "fixture-contact"),
            "The close transition includes both milestones, restricted findings, and separately mapped status and guidance.");
        Check(closed.Events is [{ Kind: WorkflowEventKind.Resolved }, { Kind: WorkflowEventKind.Closed }]
            && closed.Events[0].EventId != closed.Events[1].EventId,
            "Atomic closure still produces two independently identifiable events.");
        Check(WorkflowEvents.CanWrite(initial.ClosedAt is not null, 3, 3)
            && !WorkflowEvents.CanWrite(false, 4, 3)
            && !WorkflowEvents.CanWrite(closed.Facts.ClosedAt is not null, 4, 4)
            && !WorkflowEvents.CanWrite(closed.Facts.ClosedAt is not null, 4, null),
            "Open-state guards reject stale writes and reject sends after the close, with or without a revision.");
    }

    private static (ControlledClock Clock, DeadlinePolicy Policy, WorkflowSubmission Submission) Fixture()
    {
        var clock = new ControlledClock { Now = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero) };
        return (clock, new(clock, new FixtureRules()), new(clock.Now, "fixture-intake", "fixture-category", "fixture-mode"));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ControlledClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixtureRules : IApprovedWorkflowPolicies, IApprovedWorkflowPolicy
    {
        public string Version => "fixture-v1";
        public IApprovedWorkflowPolicy? ForSubmission(WorkflowSubmission submission) =>
            submission.IntakePolicyVersion == "fixture-intake" ? this : null;
        public IApprovedWorkflowPolicy? Find(string version) => version == Version ? this : null;
        public bool IsMeasurementEligible(WorkflowSubmission submission) => submission.Mode == "fixture-mode";
        public DateTimeOffset AcknowledgmentDeadline(WorkflowSubmission submission) => submission.SubmittedAt.AddHours(2);
        public bool SupportsComplexity(string complexity) => complexity is "first" or "second";
        public DateTimeOffset ResolutionDeadline(ResolutionDeadlineInput input) => input.OwnerChanged
            && input.PreviousDeadline is { } previous ? previous
                : input.Submission.SubmittedAt.AddHours(input.Complexity == "first" ? 8 : 12);
        public ClosedEmployeeStatus ClosedStatus(WorkflowSubmission submission) => new("fixture-closed", "fixture-contact");
    }
}
