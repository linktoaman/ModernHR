namespace HRConnect.Grievance.Persistence;

public interface IRestrictedAudit
{
    ValueTask AppendAsync(RestrictedAuditEvent entry, CancellationToken cancellationToken);
}

public sealed record RestrictedAuditEvent(
    Guid? ActorReference,
    AuditAction Action,
    DateTimeOffset OccurredAt,
    Guid? ResourceReference,
    AuditResult Result);

public enum AuditAction
{
    CaseRead = 1,
    CaseChange,
    EvidenceRead,
    EvidenceWrite,
    AccessChange
}

public enum AuditResult
{
    Allowed = 1,
    Denied,
    Failed,
    NotFound
}
