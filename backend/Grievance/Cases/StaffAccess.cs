using System.Runtime.CompilerServices;
using System.Security.Claims;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;

[assembly: InternalsVisibleTo("Grievance.Tests")]

namespace HRConnect.Grievance.Cases;

[Flags]
public enum StaffPermission
{
    Read = 1,
    Search = 2,
    Triage = 4,
    Assign = 8,
    ReportConflict = 16,
    ReadNamedReporter = 32,
    ReadEvidence = 64,
    WriteEvidence = 128,
    ReadMessages = 256,
    WriteMessages = 512,
    ReadInvestigation = 1024,
    WriteInvestigation = 2048,
    Acknowledge = 4096,
    Classify = 8192,
    Close = 16384,
    ReadResolution = 32768
}

public sealed record StaffMembership(bool ActiveCaseStaff, StaffPermission Permissions, string[] QueueGrants);

public interface ICurrentStaffDirectory
{
    ValueTask<StaffMembership?> ReadCurrentAsync(Guid actorReference, CancellationToken cancellationToken);
}

public sealed class StaffPolicy
{
    public string? ReviewedRevision { get; init; }
    public string? Jurisdiction { get; init; }
    public QueueAccess[] Queues { get; init; } = [];
    public string[] Priorities { get; init; } = [];

    internal bool IsEffective(PilotConfiguration pilot, IntakePolicy intake) =>
        !string.IsNullOrWhiteSpace(ReviewedRevision) && ReviewedRevision == pilot.ReviewedRevision
        && !string.IsNullOrWhiteSpace(Jurisdiction) && Jurisdiction == pilot.Jurisdiction
        && intake.Independent is not null && (intake.Triage ?? intake.Fallback) is not null
        && new[] { intake.Independent, intake.Triage, intake.Fallback }
            .Where(queue => queue is not null).All(queue => Queues.Contains(queue!))
        && Queues.All(queue => ValidIdentifier(queue.Queue) && ValidIdentifier(queue.Grant))
        && Queues.Select(queue => queue.Queue).Distinct(StringComparer.Ordinal).Count() == Queues.Length
        && Queues.Select(queue => queue.Grant).Distinct(StringComparer.Ordinal).Count() == Queues.Length
        && Priorities.Length > 0 && Priorities.All(ValidIdentifier)
        && Priorities.Distinct(StringComparer.Ordinal).Count() == Priorities.Length;

    private static bool ValidIdentifier(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}

internal sealed record StaffActor(Guid Reference, StaffMembership Membership)
{
    public bool Has(StaffPermission permission) => Membership.ActiveCaseStaff
        && (Membership.Permissions & permission) == permission;

    public bool HasQueue(string grant) => Membership.QueueGrants.Contains(grant, StringComparer.Ordinal);
}

internal sealed record StaffCaseScope(QueueAccess Queue, Guid? Owner, bool Conflict, string? FormerGrant,
    Guid[] ExplicitStaff, Guid[] FormerStaff, string? Priority, long Revision, bool Closed);

internal sealed class StaffAccess(PilotConfiguration pilot, IntakePolicy intake, IntakeRules intakeRules,
    StaffPolicy policy, ICurrentStaffDirectory? directory = null)
{
    public bool Ready => directory is not null && intakeRules.IsEffective(pilot) && policy.IsEffective(pilot, intake);
    public QueueAccess Independent => intake.Independent!;
    public IReadOnlyList<QueueAccess> Queues => policy.Queues;
    public string[] OrdinaryIntakeGrants { get; } = new[] { intake.Triage?.Grant, intake.Fallback?.Grant }
        .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    public QueueAccess? FindQueue(string? queue) => policy.Queues.SingleOrDefault(candidate => candidate.Queue == queue);
    public bool HasPriority(string? priority) => priority is not null && policy.Priorities.Contains(priority, StringComparer.Ordinal);

    public static Guid? ActorReference(ClaimsPrincipal principal) =>
        principal.Identity is ClaimsIdentity { IsAuthenticated: true } identity
        && principal.IsInRole("case_staff") && !principal.IsInRole("operator")
        && Guid.TryParse(identity.FindFirst(EvidenceDelivery.GrievanceActorReferenceClaim)?.Value, out var reference)
        && reference != Guid.Empty ? reference : null;

    public async ValueTask<StaffActor?> ResolveAsync(Guid? reference, CancellationToken token) =>
        Ready && reference is { } actorReference
        && await directory!.ReadCurrentAsync(actorReference, token) is { ActiveCaseStaff: true } membership
            ? new(actorReference, membership) : null;

    public bool Allows(StaffActor actor, StaffCaseScope scope, StaffPermission permission) =>
        actor.Has(permission) && FindQueue(scope.Queue.Queue) == scope.Queue
        && (!scope.Conflict || (scope.Queue == Independent && actor.HasQueue(Independent.Grant)
            && !OrdinaryIntakeGrants.Any(actor.HasQueue) && !Excluded(actor, scope)))
        && (actor.HasQueue(scope.Queue.Grant) || scope.ExplicitStaff.Contains(actor.Reference));

    public bool CanOwn(StaffActor? owner, StaffCaseScope scope) => owner is not null
        && owner.HasQueue(scope.Queue.Grant) && Allows(owner, scope, StaffPermission.Read);

    private static bool Excluded(StaffActor actor, StaffCaseScope scope) =>
        (scope.FormerGrant is not null && actor.HasQueue(scope.FormerGrant))
        || scope.FormerStaff.Contains(actor.Reference);
}
