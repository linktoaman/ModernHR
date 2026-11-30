using System.Security.Claims;

namespace HRConnect.Grievance.Persistence;

public readonly record struct CaseEvidenceReference(Guid CaseId, Guid EvidenceId);

public interface IPrivateEvidenceStore
{
    ValueTask<Stream?> OpenReadAsync(CaseEvidenceReference reference, CancellationToken cancellationToken);
}

public interface ICaseEvidenceAccess
{
    ValueTask<bool> CanReadAsync(
        ClaimsPrincipal actor, CaseEvidenceReference reference, CancellationToken cancellationToken);
}

public sealed class EvidenceDelivery(ICaseEvidenceAccess access, IPrivateEvidenceStore store, IRestrictedAudit audit)
{
    public const string GrievanceActorReferenceClaim = "grievance_actor_ref";

    public async ValueTask<Stream?> OpenAsync(
        ClaimsPrincipal actor, CaseEvidenceReference reference, CancellationToken cancellationToken)
    {
        if (actor.Identity is not ClaimsIdentity { IsAuthenticated: true } identity
            || !Guid.TryParse(identity.FindFirst(GrievanceActorReferenceClaim)?.Value, out var actorReference)
            || actorReference == Guid.Empty)
        {
            await RecordReadAsync(null, reference, AuditResult.Denied);
            return null;
        }

        Stream? stream = null;
        AuditResult result;
        try
        {
            if (await access.CanReadAsync(actor, reference, cancellationToken))
            {
                stream = await store.OpenReadAsync(reference, cancellationToken);
                result = stream is null ? AuditResult.NotFound : AuditResult.Allowed;
                if (stream is not null && !await access.CanReadAsync(actor, reference, cancellationToken))
                {
                    await stream.DisposeAsync();
                    stream = null;
                    result = AuditResult.Denied;
                }
            }
            else
            {
                result = AuditResult.Denied;
            }
        }
        catch
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }
            await RecordReadAsync(actorReference, reference, AuditResult.Failed);
            throw;
        }

        try
        {
            await RecordReadAsync(actorReference, reference, result);
            return stream;
        }
        catch
        {
            if (stream is not null)
            {
                await stream.DisposeAsync();
            }

            throw;
        }
    }

    private ValueTask RecordReadAsync(Guid? actorReference, CaseEvidenceReference reference, AuditResult result) =>
        audit.AppendAsync(new RestrictedAuditEvent(
            actorReference, AuditAction.EvidenceRead, DateTimeOffset.UtcNow,
            result == AuditResult.Allowed ? reference.EvidenceId : null, result),
            CancellationToken.None);
}
