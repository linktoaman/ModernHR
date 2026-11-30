using System.Security.Claims;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Evidence;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

internal static class EvidenceTests
{
    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-003 / AC-005: a partial object write or security rejection cannot publish evidence or alter existing case data.</summary>
    public static async Task FailedUploadsPreserveExistingRecordsAsync()
    {
        var caseId = Guid.NewGuid();
        var existing = new CaseEvidenceReference(caseId, Guid.NewGuid());
        var objects = new PrivateObjects { FailWrite = true };
        var records = new UploadRecords(existing, objects);
        objects.Bytes.Add(existing, [1]);
        var policy = new Approval();
        var audit = new TestRestrictedAudit();
        var uploader = new EvidenceUpload(records, objects, policy, audit);
        var content = new EvidenceContent("application/pdf", [2, 3]);
        var actor = Guid.NewGuid();

        var failed = await uploader.SaveAsync(actor, caseId, _ => Task.FromResult<EvidenceContent?>(content),
            Approval.Rules, CancellationToken.None);
        Assert(failed is IStatusCodeHttpResult { StatusCode: 503 } && objects.Writes == 1,
            "A partial storage failure must return a safe failure.");
        Assert(records.Pending is null && records.Available.SetEquals([existing]) && records.CaseRevision == 9
            && objects.Bytes.Count == 1 && objects.Bytes[existing] is [1],
            "Only the new pending record and partial object may be removed.");

        policy.Safe = false;
        var rejected = await uploader.SaveAsync(actor, caseId, _ => Task.FromResult<EvidenceContent?>(content),
            Approval.Rules, CancellationToken.None);
        Assert(rejected is IStatusCodeHttpResult { StatusCode: 400 } && objects.Writes == 1 && records.Pending is null
            && records.Available.SetEquals([existing]) && records.CaseRevision == 9,
            "A failed security check must leave previous case data intact without touching private storage.");
        Assert(audit.Entries.All(entry => entry is { Result: AuditResult.Failed, ResourceReference: null }),
            "Failures are audited without file or case content.");
    }

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-003 / AC-006: the same evidence route delivers to current staff and denies the former team following transfer.</summary>
    public static async Task SameDownloadPathRechecksTransferredScopeAsync()
    {
        var ordinary = new QueueAccess("ordinary-test", "ordinary-grant-test");
        var independent = new QueueAccess("independent-test", "independent-grant-test");
        var intake = new IntakePolicy { Fallback = ordinary, Independent = independent };
        var policy = new StaffAccess(new PilotConfiguration(), intake, new(intake), new StaffPolicy
        {
            Queues = [ordinary, independent]
        });
        var permissions = StaffPermission.Read | StaffPermission.ReadEvidence | StaffPermission.ReportConflict;
        var former = new StaffActor(Guid.NewGuid(), new(true, permissions, [ordinary.Grant]));
        var scope = new StaffCaseScope(ordinary, former.Reference, false, null, [], [], null, 0, false);
        var reference = new CaseEvidenceReference(Guid.NewGuid(), Guid.NewGuid());
        var access = new DownloadAccess(policy, former, scope, reference);
        var objects = new PrivateObjects();
        objects.Bytes.Add(reference, [7]);
        var audit = new TestRestrictedAudit();
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, "case_staff"),
                 new Claim(EvidenceDelivery.GrievanceActorReferenceClaim, former.Reference.ToString())], "staff-test"))
        };
        context.Request.Path = $"/api/v1/staff/cases/{reference.CaseId}/evidence/{reference.EvidenceId}";

        var success = await EvidenceApi.DownloadAsync(context, reference, access, objects, audit);
        Assert(success is FileStreamHttpResult && context.Response.Headers.CacheControl == "private, no-store",
            "The authorized app route returns a private, non-cacheable file result.");
        await using (var stream = ((FileStreamHttpResult)success).FileStream)
        {
            Assert(stream.ReadByte() == 7, "The response carries the matching private evidence bytes.");
        }

        access.Scope = Triage.Plan(policy, former, scope, new("reportConflict", 0, Guid.NewGuid()), null, null)
            ?? throw new InvalidOperationException("The transfer must be valid.");
        var denied = await EvidenceApi.DownloadAsync(context, reference, access, objects, audit);
        Assert(denied is IStatusCodeHttpResult { StatusCode: 404 } && objects.Reads == 1,
            "Reusing the path after transfer cannot read from object storage.");
        Assert(audit.Entries is [{ Result: AuditResult.Allowed }, { Result: AuditResult.Denied }],
            "Both the successful access and the denial are audited.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class DownloadAccess(StaffAccess access, StaffActor staff, StaffCaseScope scope,
        CaseEvidenceReference available) : ICaseEvidenceAccess
    {
        public StaffCaseScope Scope { get; set; } = scope;

        public ValueTask<bool> CanReadAsync(ClaimsPrincipal actor, CaseEvidenceReference reference, CancellationToken token) =>
            ValueTask.FromResult(StaffAccess.ActorReference(actor) == staff.Reference && reference == available
                && access.Allows(staff, Scope, StaffPermission.Read | StaffPermission.ReadEvidence));
    }

    private sealed class Approval : IApprovedEvidencePolicy
    {
        public static readonly ApprovedEvidenceRules Rules = new("reviewed-test", 32, ["application/pdf"],
            TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
        public bool Safe { get; set; } = true;
        public ApprovedEvidenceRules ForPilot(string reviewedRevision, string jurisdiction) => Rules;
        public ValueTask<bool> IsSafeAsync(ReadOnlyMemory<byte> content, string mediaType, CancellationToken token) =>
            ValueTask.FromResult(Safe);
    }

    private sealed class PrivateObjects : IPrivateEvidenceObjects
    {
        public Dictionary<CaseEvidenceReference, byte[]> Bytes { get; } = [];
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        public bool FailWrite { get; init; }

        public Task PutNewAsync(CaseEvidenceReference reference, ReadOnlyMemory<byte> content, CancellationToken token)
        {
            Writes++;
            Bytes.Add(reference, content.ToArray());
            return FailWrite ? Task.FromException(new IOException("Simulated partial write.")) : Task.CompletedTask;
        }

        public Task DeleteIfPresentAsync(CaseEvidenceReference reference, CancellationToken token)
        {
            Bytes.Remove(reference);
            return Task.CompletedTask;
        }

        public ValueTask<Stream?> OpenReadAsync(CaseEvidenceReference reference, CancellationToken token)
        {
            Reads++;
            return ValueTask.FromResult<Stream?>(Bytes.TryGetValue(reference, out var bytes) ? new MemoryStream(bytes) : null);
        }
    }

    private sealed class UploadRecords(CaseEvidenceReference existing, IPrivateEvidenceObjects objects) : IEvidenceUploadRecords
    {
        public HashSet<CaseEvidenceReference> Available { get; } = [existing];
        public CaseEvidenceReference? Pending { get; private set; }
        public int CaseRevision { get; private set; } = 9;

        public Task<bool> ReserveAsync(Guid? actor, CaseEvidenceReference reference, ApprovedEvidenceRules rules,
            CancellationToken token)
        {
            Pending = reference;
            return Task.FromResult(true);
        }

        public async Task<StaffActionStatus> PublishAsync(Guid? actor, CaseEvidenceReference reference, EvidenceContent content,
            ApprovedEvidenceRules rules, Func<CancellationToken, Task> put, CancellationToken token)
        {
            await put(token);
            Pending = null;
            Available.Add(reference);
            CaseRevision++;
            return StaffActionStatus.Applied;
        }

        public async Task DiscardPendingAsync(CaseEvidenceReference reference, CancellationToken token)
        {
            if (Pending == reference)
            {
                await objects.DeleteIfPresentAsync(reference, token);
                Pending = null;
            }
        }
    }
}
