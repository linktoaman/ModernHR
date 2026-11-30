using System.Security.Claims;
using System.Text.Json;
using HRConnect.Identity.Eligibility;
using HRConnect.Identity.Ownership;
using HRConnect.Identity.Persistence;
using HRConnect.Identity.Sessions;
using Microsoft.Extensions.Options;

const string employeeId = "synthetic-employee";
var settings = Options.Create(new IdentityPilotOptions
{
    SnapshotMaximumAge = TimeSpan.FromHours(1),
    SessionMaximumAge = TimeSpan.FromMinutes(15)
});

await PartialSnapshotStalenessAndRevocationAsync();
await CorporateAssertionMustBeCurrentAsync();
await AnonymousReferencesAreCaseScopedAsync();

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 / TASK-001 / AC-001: invalid imports retain the last snapshot; expiry and revoked eligibility deny new, owner and list access.</summary>
async Task PartialSnapshotStalenessAndRevocationAsync()
{
    var clock = new TestClock();
    var store = new TestStore(clock, settings.Value.SnapshotMaximumAge);
    var source = new TestSource();
    var import = new EligibilityImport(source, store, settings, clock);
    var ownership = new CaseOwnership(store);
    var existingCase = Guid.NewGuid();
    var original = new HrEligibilityBatch(1, clock.Now, true, 1, [new(employeeId, true)]);
    source.Batch = original;
    Assert(await import.ImportAsync(default), "Complete snapshot is accepted.");
    Assert(await ownership.LinkAsync(employeeId, existingCase, false, null, default) is not null,
        "Eligible employee can link a case.");

    clock.Now += TimeSpan.FromMinutes(20);
    source.Batch = new(2, clock.Now, true, 2, [new(employeeId, false)]);
    Assert(!await import.ImportAsync(default) && store.Publications == 1, "A short batch never reaches activation.");
    source.Batch = new(2, clock.Now, true, 2, [new(employeeId, false), new(employeeId, true)]);
    Assert(!await import.ImportAsync(default) && store.Publications == 1, "A duplicate employee invalidates the batch.");
    Assert((await ownership.CheckOwnerAsync(employeeId, existingCase, default)).Owned, "Existing access remains valid.");
    source.Batch = original;
    Assert(await import.ImportAsync(default) && await store.ReadActiveTimestampAsync(default) == original.AsOf,
        "Retrying a complete generation does not refresh it.");

    clock.Now = original.AsOf + settings.Value.SnapshotMaximumAge;
    await AssertDeniedAsync(ownership, existingCase);
    source.Batch = new(2, clock.Now, true, 1, [new(employeeId, false)]);
    Assert(await import.ImportAsync(default), "Complete revocation generation is activated.");
    await AssertDeniedAsync(ownership, existingCase);
    source.Batch = new(3, clock.Now, true, 0, []);
    Assert(await import.ImportAsync(default), "An explicitly complete empty snapshot is accepted.");
    await AssertDeniedAsync(ownership, existingCase);
}

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 / TASK-001 / AC-001: the IAM adapter is consulted again on return and expired assertions are denied.</summary>
async Task CorporateAssertionMustBeCurrentAsync()
{
    var clock = new TestClock();
    var iam = new TestIam { Session = new(employeeId, clock.Now, clock.Now.AddMinutes(10)) };
    var sessions = new CorporateSession(iam, settings, clock);
    var workload = new ClaimsPrincipal(new ClaimsIdentity("synthetic-workload"));
    Assert(await sessions.ResolveAsync("synthetic-assertion", workload, false, default) is not null,
        "Current corporate session is accepted.");
    iam.Revoked = true;
    Assert(await sessions.ResolveAsync("synthetic-assertion", workload, false, default) is null && iam.Checks == 2,
        "Revocation is checked even for a previously accepted assertion.");
    iam.Revoked = false;
    clock.Now += TimeSpan.FromMinutes(10);
    Assert(await sessions.ResolveAsync("synthetic-assertion", workload, false, default) is null,
        "A session at its expiry is denied.");
}

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 / TASK-001 / AC-002: two anonymous links have different reporter references and serialize no shared identifier or name.</summary>
async Task AnonymousReferencesAreCaseScopedAsync()
{
    var clock = new TestClock();
    var store = new TestStore(clock, settings.Value.SnapshotMaximumAge);
    var ownership = new CaseOwnership(store);
    await store.PublishAsync(new(1, clock.Now, [new(employeeId, true)]), default);
    var firstCase = Guid.NewGuid();
    var secondCase = Guid.NewGuid();
    var first = await ownership.LinkAsync(employeeId, firstCase, false, "synthetic-label", default);
    var second = await ownership.LinkAsync(employeeId, secondCase, false, "synthetic-label", default);
    Assert(first is not null && second is not null && first.ReporterReference != second.ReporterReference,
        "Anonymous reporter references differ across cases.");
    foreach (var link in new[] { first, second })
    {
        using var payload = JsonSerializer.SerializeToDocument(link, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert(payload.RootElement.EnumerateObject().Select(property => property.Name).SequenceEqual(["reporterReference"]),
            "Anonymous link payload exposes only the per-case reporter reference.");
    }
    Assert(await ownership.LinkAsync(employeeId, firstCase, false, null, default) == first,
        "Retry of the same case returns the existing case-scoped reference.");
    Assert(await ownership.LinkAsync(employeeId, firstCase, true, "synthetic-label", default) is null,
        "An anonymous link cannot be changed into a named link.");
}

async Task AssertDeniedAsync(CaseOwnership ownership, Guid existingCase)
{
    Assert(!(await ownership.CheckEligibilityAsync(employeeId, default)).Allowed, "Intake eligibility is denied.");
    Assert(await ownership.LinkAsync(employeeId, Guid.NewGuid(), false, null, default) is null, "New links are denied.");
    Assert(!(await ownership.CheckOwnerAsync(employeeId, existingCase, default)).Owned, "Return access is denied.");
    Assert(await ownership.ListAsync(employeeId, default) is null, "Owned case listing is denied.");
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class TestSource : IApprovedHrEligibilitySource
{
    public HrEligibilityBatch? Batch { get; set; }
    public ValueTask<HrEligibilityBatch?> ReadAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Batch);
}

sealed class TestIam : IApprovedCorporateIam
{
    public ValidatedEmployeeSession? Session { get; init; }
    public bool Revoked { get; set; }
    public int Checks { get; private set; }

    public ValueTask<ValidatedEmployeeSession?> ValidateCurrentAsync(string assertion, ClaimsPrincipal workload,
        bool namedSubmission, CancellationToken cancellationToken)
    {
        Checks++;
        return ValueTask.FromResult(Revoked ? null : Session);
    }
}

sealed class TestStore(TestClock clock, TimeSpan maximumAge) : IIdentityStore
{
    private EligibilitySnapshot? active;
    private readonly Dictionary<Guid, (string EmployeeId, Guid Reference, bool Named)> links = new();
    public int Publications { get; private set; }

    public Task<bool> PublishAsync(EligibilitySnapshot snapshot, CancellationToken cancellationToken)
    {
        Publications++;
        if (active is null || snapshot.Revision > active.Revision)
        {
            active = snapshot;
        }
        return Task.FromResult(snapshot.Revision == active.Revision);
    }

    public Task<DateTimeOffset?> ReadActiveTimestampAsync(CancellationToken cancellationToken) => Task.FromResult(active?.AsOf);

    public Task<TResult?> ForEligibleAccountAsync<TResult>(string employeeId,
        Func<IEligibleCaseAccess, CancellationToken, Task<TResult?>> operation, CancellationToken cancellationToken)
        where TResult : class =>
        active is not null && EligibilitySnapshot.IsFresh(active.AsOf, clock.Now, maximumAge)
            && active.Rows.Any(row => row.EmployeeId == employeeId && row.Eligible)
            ? operation(new TestAccount(employeeId, links), cancellationToken) : Task.FromResult<TResult?>(null);

    private sealed class TestAccount(string employeeId, Dictionary<Guid, (string EmployeeId, Guid Reference, bool Named)> links)
        : IEligibleCaseAccess
    {
        public Task<Guid?> LinkAsync(Guid caseId, Guid newReporterReference, bool namedSubmission, CancellationToken cancellationToken)
        {
            links.TryAdd(caseId, (employeeId, newReporterReference, namedSubmission));
            var link = links[caseId];
            return Task.FromResult<Guid?>(link.EmployeeId == employeeId && link.Named == namedSubmission ? link.Reference : null);
        }

        public Task<bool> OwnsAsync(Guid caseId, CancellationToken cancellationToken) =>
            Task.FromResult(links.TryGetValue(caseId, out var link) && link.EmployeeId == employeeId);

        public Task<IReadOnlyList<Guid>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(links.Where(entry => entry.Value.EmployeeId == employeeId)
                .Select(entry => entry.Key).ToArray());
    }
}
