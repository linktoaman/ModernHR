using System.Security.Claims;
using System.Text.Json;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.AspNetCore.Http;

internal static class IntakeTests
{
    /// <summary>ab71633e3b9745a5a5742419a59990ca / TASK-001 / AC-001: tracker reads require the current eligible owner and list output omits receipt guidance.</summary>
    public static async Task TrackerRequiresCurrentOwnerAsync()
    {
        var (creation, store, identity) = Setup();
        var owner = Employee();
        var receipt = (await creation.SubmitAsync(owner, Input("yes"), default)).Receipt
            ?? throw new InvalidOperationException("Synthetic case did not commit.");
        var tracker = new TrackerProjection(store, identity);
        Assert(await tracker.ReadAsync(owner, receipt.CaseId, default) is { CanCompose: true }
            && (await tracker.ListAsync(owner, default))?.Single().CaseId == receipt.CaseId,
            "The eligible owner can read the case and list it.");
        Assert(!JsonSerializer.Serialize(await tracker.ListAsync(owner, default)).Contains(receipt.Guidance),
            "The list must omit receipt guidance.");
        Assert(await tracker.ReadAsync(Employee(), receipt.CaseId, default) is null
            && await tracker.ReadAsync(new DefaultHttpContext(), receipt.CaseId, default) is null,
            "Another employee and an unauthenticated request must not get the projection.");
        identity.Eligible = false;
        Assert(await tracker.ReadAsync(owner, receipt.CaseId, default) is null
            && await tracker.ListAsync(owner, default) is null && !await tracker.OwnsAsync(owner, receipt.CaseId, default),
            "Losing eligibility must prevent reads and sends even when the ownership link remains.");
    }

    /// <summary>b787f3d5b5b6414a862a7ce9e83f9693 / TASK-002 / AC-003: stale, missing and invalid applicable answers never stage or link a case or return a receipt.</summary>
    public static async Task ValidationLeavesNoCaseAsync()
    {
        var (creation, store, identity) = Setup();
        var employee = Employee();
        var valid = Input("yes");
        var stale = await creation.SubmitAsync(employee, valid with { PolicyVersion = "previous" }, default);
        var missing = Input("yes");
        missing.Answers!.Remove("context");
        var incomplete = await creation.SubmitAsync(employee, missing, default);
        var invalid = await creation.SubmitAsync(employee, Input("not-a-choice"), default);

        Assert(stale.Receipt is null && stale.Error?.Code == "policy_review_required", "Stale policy must require review.");
        Assert(incomplete.Receipt is null && incomplete.Error?.Fields?["answers.context"].Single() == "required",
            "The required conditional question must be reported.");
        Assert(invalid.Receipt is null && invalid.Error?.Fields?["answers.conflict"].Single() == "invalid",
            "An invalid controlling answer must be reported.");
        Assert(store.Count == 0 && identity.LinkCalls == 0 && (await creation.ListAsync(employee, default))?.Count == 0,
            "No failed validation may stage, link, or expose a case.");

        var noConflict = Input("no");
        noConflict.Answers!["context"] = JsonSerializer.SerializeToElement(new { ignored = true });
        Assert((await creation.SubmitAsync(employee, noConflict, default)).Receipt is not null
            && !store.LastDecision!.Answers.ContainsKey("context") && store.LastDecision.InitialAccess.Queue == "triage-test",
            "Ignore inapplicable answers and use the configured triage queue.");
    }

    /// <summary>b787f3d5b5b6414a862a7ce9e83f9693 / TASK-002 / AC-004: an interruption after durable linkage resumes one case with only the independent grant and owner-only tracker visibility.</summary>
    public static async Task InterruptedConflictSubmissionResumesAsync()
    {
        var (creation, store, identity) = Setup();
        var employee = Employee();
        var otherEmployee = Employee();
        var input = Input("yes");
        identity.InterruptNextLink = true;
        try
        {
            await creation.SubmitAsync(employee, input, default);
            throw new InvalidOperationException("Expected interruption after the identity write.");
        }
        catch (HttpRequestException)
        {
        }

        var caseId = identity.CaseId;
        Assert(store.Count == 1 && store.ActiveGrant is null && await creation.ReadAsync(employee, caseId, default) is null
            && (await creation.ListAsync(employee, default))?.Count == 0, "A linked but staged case must remain invisible.");
        Assert((await creation.SubmitAsync(employee, Input("no"), default)).Error?.Code == "retry_conflict",
            "The key must not accept another payload even before activation.");

        var receipt = (await creation.SubmitAsync(employee, input, default)).Receipt;
        var replay = (await creation.SubmitAsync(employee, input, default)).Receipt;
        Assert(receipt?.CaseId == caseId && replay == receipt && store.Count == 1 && identity.LinkCalls == 2,
            "Same-owner retry must resume the original case and replay the committed result.");
        Assert(store.LastDecision is { Conflict: true, SuggestedRoute: "suggested-test" }
            && store.ActiveGrant == new QueueAccess("independent-test", "independent-grant-test"),
            "A conflicted case must never grant triage, fallback, or the suggested team access.");
        Assert(await creation.ReadAsync(employee, caseId, default) == receipt
            && (await creation.ListAsync(employee, default))?.Single() == receipt
            && await creation.ReadAsync(otherEmployee, caseId, default) is null
            && (await creation.ListAsync(otherEmployee, default))?.Count == 0, "Only the eligible owner may read the receipt.");
        var separate = (await creation.SubmitAsync(otherEmployee, input, default)).Receipt;
        Assert(separate is not null && separate.CaseId != caseId && store.Count == 2,
            "Another owner using the same token must not retrieve or block the original result.");
    }

    private static (CaseCreation Creation, TestStore Store, TestIdentity Identity) Setup()
    {
        var policy = new IntakeRules(new IntakePolicy
        {
            Version = "test-version", ReviewedRevision = "test-review", Jurisdiction = "test-jurisdiction",
            Modes = [new("anonymous-test", "Anonymous test disclosure", false), new("named-test", "Named test disclosure", true)],
            Notices = ["Test notice"], UrgentChannels = ["Test urgent channel"],
            Categories = [new("test-category", "Test category",
                [new("conflict", "Conflict?", true, 3, ["yes", "no"]),
                 new("context", "Context?", true, 100, When: new("conflict", "yes"))])],
            Signals = [new("test-category", new("conflict", "yes"), "conflicted-test", true, "suggested-test")],
            Independent = new("independent-test", "independent-grant-test"),
            Triage = new("triage-test", "triage-grant-test"), Fallback = new("fallback-test", "fallback-grant-test"),
            InitialStatus = "Test status", EmployeeGuidance = "Test guidance"
        });
        Assert(policy.IsEffective(new PilotConfiguration { ReviewedRevision = "test-review", Jurisdiction = "test-jurisdiction" }),
            "Synthetic policy should be valid.");
        var store = new TestStore();
        var identity = new TestIdentity();
        return (new(store, identity, policy, new byte[32], TimeProvider.System), store, identity);
    }

    private static IntakeSubmission Input(string conflict) => new("test-version", "anonymous-test", "test-category",
        new() { ["conflict"] = JsonSerializer.SerializeToElement(conflict), ["context"] = JsonSerializer.SerializeToElement("test") },
        "test-retry-token-001");

    private static DefaultHttpContext Employee() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(EvidenceDelivery.GrievanceActorReferenceClaim,
            Guid.NewGuid().ToString())], "test-session"))
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class TestStore : ICaseStore
    {
        private readonly Dictionary<string, (StagedCase Stage, EmployeeCase Projection)> _reservations = [];
        private readonly Dictionary<Guid, QueueAccess> _planned = [];
        public int Count => _reservations.Count;
        public IntakeDecision? LastDecision { get; private set; }
        public QueueAccess? ActiveGrant { get; private set; }

        public Task<StagedCase?> FindRetryAsync(byte[] retryKey, CancellationToken token) =>
            Task.FromResult<StagedCase?>(_reservations.GetValueOrDefault(Convert.ToHexString(retryKey)).Stage);

        public Task<StagedCase> StageAsync(byte[] retryKey, byte[] fingerprint, Guid caseId, DateTimeOffset submittedAt,
            string policyVersion, string policyStamp, IntakeDecision decision, string status, string guidance, CancellationToken token)
        {
            LastDecision = decision;
            _planned.Add(caseId, decision.InitialAccess);
            var stage = new StagedCase(caseId, fingerprint, policyStamp, decision.Mode.Named, false);
            _reservations.Add(Convert.ToHexString(retryKey), (stage,
                new(caseId, decision.CategoryId, status, decision.Mode.Id, submittedAt, guidance)));
            return Task.FromResult(stage);
        }

        public Task ActivateAsync(Guid caseId, ReporterLink link, CancellationToken token)
        {
            var reservation = _reservations.Single(pair => pair.Value.Stage.CaseId == caseId);
            _reservations[reservation.Key] = (reservation.Value.Stage with { Committed = true }, reservation.Value.Projection);
            ActiveGrant = _planned[caseId];
            return Task.CompletedTask;
        }

        public async Task<EmployeeCase?> ReadAsync(Guid caseId, CancellationToken token) =>
            (await ListAsync([caseId], token)).SingleOrDefault();

        public async Task<TrackerDetail?> ReadTrackerAsync(Guid caseId, CancellationToken token) =>
            await ReadAsync(caseId, token) is { } item ? new(item.CaseId, item.CategoryId, item.Status, item.Mode,
                item.SubmittedAt, new(item.SubmittedAt, null, null), [], true, null) : null;

        public Task<IReadOnlyList<EmployeeCase>> ListAsync(Guid[] caseIds, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<EmployeeCase>>(_reservations.Values
                .Where(value => value.Stage.Committed && caseIds.Contains(value.Stage.CaseId))
                .Select(value => value.Projection).ToArray());
    }

    private sealed class TestIdentity : IEmployeeCaseIdentity
    {
        private readonly Dictionary<Guid, (string? Owner, ReporterLink Link)> _links = [];
        public Guid CaseId { get; private set; }
        public int LinkCalls { get; private set; }
        public bool InterruptNextLink { get; set; }

        public bool Eligible { get; set; } = true;

        public Task<bool> IsEligibleAsync(HttpContext context, CancellationToken token) => Task.FromResult(Eligible);

        public Task<bool> OwnsAsync(HttpContext context, Guid caseId, CancellationToken token) =>
            Task.FromResult(Eligible && _links.TryGetValue(caseId, out var value) && value.Owner == Actor(context));

        public Task<Guid[]?> ListOwnedAsync(HttpContext context, CancellationToken token) =>
            Task.FromResult<Guid[]?>(Eligible
                ? _links.Where(pair => pair.Value.Owner == Actor(context)).Select(pair => pair.Key).ToArray() : null);

        public Task<ReporterLink?> LinkAsync(HttpContext context, Guid caseId, bool named, CancellationToken token)
        {
            CaseId = caseId;
            LinkCalls++;
            _links.TryAdd(caseId, (Actor(context), new(Guid.NewGuid(), null)));
            if (InterruptNextLink)
            {
                InterruptNextLink = false;
                throw new HttpRequestException("Synthetic loss of the link response.");
            }
            return Task.FromResult<ReporterLink?>(_links[caseId].Link);
        }

        private static string? Actor(HttpContext context) =>
            context.User.FindFirst(EvidenceDelivery.GrievanceActorReferenceClaim)?.Value;
    }
}
