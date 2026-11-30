using System.Text.Json.Serialization;

namespace HRConnect.Grievance.Cases;

public sealed record WorkflowSubmission(DateTimeOffset SubmittedAt, string IntakePolicyVersion, string CategoryId,
    string Mode);

public sealed record ResolutionDeadlineInput(WorkflowSubmission Submission, DateTimeOffset ChangedAt,
    string Complexity, string? PreviousComplexity, DateTimeOffset? PreviousDeadline, bool RoutingChanged,
    bool OwnerChanged);

public sealed record ClosedEmployeeStatus(string Status, string Guidance);

public interface IApprovedWorkflowPolicies
{
    IApprovedWorkflowPolicy? ForSubmission(WorkflowSubmission submission);
    IApprovedWorkflowPolicy? Find(string version);
}

public interface IApprovedWorkflowPolicy
{
    string Version { get; }
    bool IsMeasurementEligible(WorkflowSubmission submission);
    DateTimeOffset AcknowledgmentDeadline(WorkflowSubmission submission);
    bool SupportsComplexity(string complexity);
    IReadOnlyList<string> ApprovedComplexities => [];
    DateTimeOffset ResolutionDeadline(ResolutionDeadlineInput input);
    ClosedEmployeeStatus ClosedStatus(WorkflowSubmission submission);
}

internal sealed class WorkflowPolicyUnavailableException : Exception { }

[JsonConverter(typeof(JsonStringEnumConverter<DeadlineFlag>))]
internal enum DeadlineFlag { Pending, Overdue, Met, Late, MissingComplexity }

internal sealed record TimingFacts(string PolicyVersion, bool MeasurementEligible, DateTimeOffset AcknowledgmentDueAt,
    DateTimeOffset? AcknowledgedAt = null, string? Complexity = null, DateTimeOffset? ResolutionDueAt = null,
    DateTimeOffset? ResolvedAt = null, DateTimeOffset? ClosedAt = null);

internal sealed record StaffTiming(DateTimeOffset AcknowledgmentDueAt, DateTimeOffset? AcknowledgedAt,
    DeadlineFlag Acknowledgment, string? Complexity, DateTimeOffset? ResolutionDueAt, DateTimeOffset? ResolvedAt,
    DeadlineFlag Resolution, DateTimeOffset? ClosedAt);

internal sealed class DeadlinePolicy(TimeProvider clock, IApprovedWorkflowPolicies? policies)
{
    public DateTimeOffset Now => AtDatabasePrecision(clock.GetUtcNow());

    public TimingFacts Start(WorkflowSubmission submission)
    {
        var rules = policies?.ForSubmission(submission);
        if (rules is null || string.IsNullOrWhiteSpace(rules.Version))
        {
            throw new WorkflowPolicyUnavailableException();
        }
        return new(rules.Version, rules.IsMeasurementEligible(submission),
            AtDatabasePrecision(rules.AcknowledgmentDeadline(submission)));
    }

    public IApprovedWorkflowPolicy Rules(TimingFacts facts) => FindRules(facts)
        ?? throw new WorkflowPolicyUnavailableException();

    public IApprovedWorkflowPolicy? FindRules(TimingFacts facts) =>
        policies?.Find(facts.PolicyVersion) is { } rules && rules.Version == facts.PolicyVersion ? rules : null;

    public TimingFacts RecomputeResolution(WorkflowSubmission submission, TimingFacts facts, string complexity,
        DateTimeOffset at, bool routingChanged = false, bool ownerChanged = false) => facts with
        {
            Complexity = complexity,
            ResolutionDueAt = AtDatabasePrecision(Rules(facts).ResolutionDeadline(new(submission, at, complexity,
                facts.Complexity, facts.ResolutionDueAt, routingChanged, ownerChanged)))
        };

    public static StaffTiming Project(TimingFacts facts, DateTimeOffset at) => new(facts.AcknowledgmentDueAt,
        facts.AcknowledgedAt,
        Flag(facts.AcknowledgmentDueAt, facts.AcknowledgedAt, at),
        facts.Complexity, facts.ResolutionDueAt, facts.ResolvedAt,
        facts.ResolutionDueAt is { } due ? Flag(due, facts.ResolvedAt, at) : DeadlineFlag.MissingComplexity,
        facts.ClosedAt);

    private static DeadlineFlag Flag(DateTimeOffset due, DateTimeOffset? completed, DateTimeOffset at) =>
        completed is { } occurred ? occurred <= due ? DeadlineFlag.Met : DeadlineFlag.Late
        : at <= due ? DeadlineFlag.Pending : DeadlineFlag.Overdue;

    private static DateTimeOffset AtDatabasePrecision(DateTimeOffset instant) =>
        new(instant.UtcTicks - instant.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
}
