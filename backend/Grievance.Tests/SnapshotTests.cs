using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using HRConnect.Grievance.Oversight;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class SnapshotTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly SnapshotDisclosureChecks Passed = new(true, true, true, true);

    /// <summary>17017d4258fb4681a105e863e47e04a3 / TASK-002 / AC-002: publication requires a complete approved set and joint review; small values and their complements are not released.</summary>
    public static async Task WithholdsUncheckedSetsAsync()
    {
        var approval = Release("checked");
        var provider = new ApprovalSource(null);
        var batch = new CandidateBatch(approval.Views.Select(Candidate).ToImmutableArray());
        var journal = new Journal();
        var prior = Project(Release("prior"));
        journal.History = prior;
        var gate = new Reviewer();
        var publisher = Create(gate);
        var token = CancellationToken.None;

        Check(await publisher.PublishAsync(token) == SnapshotPublicationOutcome.Withheld && batch.Reads == 0,
            "Missing approval must not read input or publish.");
        provider.Approval = approval;
        Check(await Create(null).PublishAsync(token) == SnapshotPublicationOutcome.Withheld && batch.Reads == 0,
            "Missing reviewer must not read input or publish.");

        var complete = batch.Candidates;
        batch.Candidates = [complete[0]];
        Check(await publisher.PublishAsync(token) == SnapshotPublicationOutcome.Withheld && gate.Last is null,
            "An incomplete candidate set is never presented for publication.");
        batch.Candidates = complete;
        Check(await publisher.PublishAsync(token) == SnapshotPublicationOutcome.Withheld && journal.Released.IsEmpty,
            "An absent review outcome must not publish.");
        gate.Checks = Passed with { PriorReleases = false };
        Check(await publisher.PublishAsync(token) == SnapshotPublicationOutcome.Withheld && journal.Released.IsEmpty,
            "A failed joint inference check withholds the entire set.");
        Check(gate.Last is { Proposed.Length: 2, Candidates.Length: 2 } seen && seen.PriorReleases.SequenceEqual(prior),
            "Review must include overlapping views, staging values, and prior releases.");

        gate.Checks = Passed;
        Check(await publisher.PublishAsync(token) == SnapshotPublicationOutcome.Published && journal.Released.Length == 2,
            "Only the checked set is committed.");
        var snapshot = journal.Released[0];
        Check(snapshot.Categories is [{ Id: "small", Value: null, Suppressed: true }, { Id: "large", Value: 12 }]
            && snapshot.Acknowledgment is { Value: null, Suppressed: true }
            && snapshot.Resolution is [{ Value: 50, Suppressed: false }],
            "Small categories and the small complement stay suppressed; labels keep approval order.");

        SnapshotPublisher Create(ISnapshotDisclosureReviewer? reviewer) => new(new FixedClock(), () => true, provider,
            reviewer, batch, journal, NullLogger<SnapshotPublisher>.Instance);
    }

    /// <summary>17017d4258fb4681a105e863e47e04a3 / TASK-002 / AC-003: authorization and allowlisted query validation protect the exact published projection, without fallback.</summary>
    public static async Task ReadsOnlyPublishedViewsAsync()
    {
        var approval = Release("checked");
        var approvals = new ApprovalSource(approval);
        var expected = Project(approval)[0];
        var reader = new PublishedReader { Result = expected };
        await using var host = global::GrievanceHost.Build([], builder =>
        {
            builder.Services.AddSingleton<IPilotIntegrationReadiness>(new Ready());
            builder.Services.AddSingleton<IApprovedSnapshotReleases>(approvals);
            builder.Services.AddSingleton<IPublishedSnapshotReader>(reader);
            builder.Configuration["Pilot:Enabled"] = "true";
            builder.Configuration["Pilot:SchemaVersion"] = "1";
            foreach (var key in new[] { "ReviewedRevision", "Jurisdiction", "AccessPrivacyEvidence", "AccessibilityEvidence",
                "RecoveryEvidence", "OperationsEvidence", "HrApproval", "LegalApproval", "PrivacyApproval", "SecurityApproval" })
            {
                builder.Configuration[$"Pilot:{key}"] = "approved-fixture";
            }
        });
        await using var scope = host.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var endpoint = ((IEndpointRouteBuilder)host).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(item => item.RoutePattern.RawText == "/api/v1/oversight/snapshots");
        var policy = await AuthorizationPolicy.CombineAsync(scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>(),
            endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());
        Check(policy is not null, "Snapshot route requires a server authorization policy.");
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        Check(!(await authorization.AuthorizeAsync(User("case_staff"), context, policy!.Requirements)).Succeeded
            && !(await authorization.AuthorizeAsync(User("oversight", "operator"), context, policy.Requirements)).Succeeded
            && (await authorization.AuthorizeAsync(User("oversight"), context, policy.Requirements)).Succeeded,
            "Only the designated non-operator role can enter the endpoint.");

        Check(Status(await Read("?periodId=period&sliceId=slice&caseId=ignored")) == 400
            && Status(await Read("?periodId=period&sliceId=slice&sliceId=other")) == 400
            && Status(await Read("?periodId=period&sliceId=unapproved")) == 400 && reader.Reads == 0,
            "Non-allowlisted and ambiguous filters must not read storage.");

        var result = await Read("?periodId=period&sliceId=slice");
        Check(Status(result) == 200 && result is IValueHttpResult { Value: PublishedSnapshot payload }
            && ReferenceEquals(payload, expected) && reader.Request == ("checked", "period", "slice"),
            "The API serves exactly the published projection for the approved coordinate and version.");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(((IValueHttpResult)result).Value, SnapshotDatabase.Json));
        Check(json.RootElement.EnumerateObject().Select(item => item.Name).ToHashSet(StringComparer.Ordinal)
            .SetEquals(["periodId", "sliceId", "version", "categories", "acknowledgment", "resolution"]),
            "The wire shape has no case, denominator, total, or internal review metadata.");

        reader.Result = null;
        Check(Status(await Read("?periodId=period&sliceId=slice")) == 404 && reader.Reads == 2,
            "Missing or withdrawn data cannot trigger fallback reads.");
        approvals.Approval = approval with { ExpiresAt = Now };
        Check(Status(await Read("?periodId=period&sliceId=slice")) == 404 && reader.Reads == 2,
            "Expired approval cannot read storage.");

        Task<IResult> Read(string query)
        {
            context.Request.QueryString = new QueryString(query);
            return OversightApi.ReadAsync(context, new FixedClock());
        }
    }

    private static SnapshotReleaseApproval Release(string version) => new(version, Now.AddDays(1), 5,
        [View("period", Now.AddDays(-14)), View("overlap", Now.AddDays(-7))]);

    private static SnapshotViewApproval View(string periodId, DateTimeOffset startsAt) => new(
        new ReportingPolicy("measurement", periodId, "slice", startsAt, Now.AddDays(-1), Now,
            Set("large", "small"), Set("workflow"), Set("tier"), ClassificationBasis.FirstClassification,
            UnclassifiedTreatment.ExcludeFromResolution, PendingTreatment.ExcludeFromMeasurement,
            PendingTreatment.ExcludeFromMeasurement, 3),
        [new("small", "Category A"), new("large", "Category B")], "Acknowledgment", [new("tier", "Tier A")]);

    private static ReportingCandidate Candidate(SnapshotViewApproval view) => new(view.Reporting.Version, view.Reporting.PeriodId,
        view.Reporting.SliceId, Now, new Dictionary<string, int?> { ["large"] = 12, ["small"] = 4 }, new(10, 12),
        new Dictionary<string, KpiCount?> { ["tier"] = new(6, 12) });

    private static ImmutableArray<PublishedSnapshot> Project(SnapshotReleaseApproval release) =>
        SuppressionPolicy.Project(release, release.Views.Select(Candidate).ToImmutableArray(), Now);

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.Ordinal);
    private static int? Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode;

    private static ClaimsPrincipal User(params string[] roles) =>
        new(new ClaimsIdentity(roles.Select(role => new Claim(ClaimTypes.Role, role)), "fixture"));

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Ready : IPilotIntegrationReadiness
    {
        public bool IsReady(PilotConfiguration configuration) => true;
    }

    private sealed class ApprovalSource(SnapshotReleaseApproval? approval) : IApprovedSnapshotReleases
    {
        public SnapshotReleaseApproval? Approval { get; set; } = approval;
        public SnapshotReleaseApproval? Current(DateTimeOffset now) => Approval;
    }

    private sealed class CandidateBatch(ImmutableArray<ReportingCandidate> candidates) : ISnapshotCandidateBatch
    {
        public ImmutableArray<ReportingCandidate> Candidates { get; set; } = candidates;
        public int Reads { get; private set; }

        public Task<ImmutableArray<ReportingCandidate>> StageAsync(SnapshotReleaseApproval approval,
            DateTimeOffset now, CancellationToken token)
        {
            Reads++;
            return Task.FromResult(Candidates);
        }
    }

    private sealed class Journal : ISnapshotJournal
    {
        public ImmutableArray<PublishedSnapshot> History { get; set; } = [];
        public ImmutableArray<PublishedSnapshot> Released { get; private set; } = [];

        public async Task<bool> TryPublishAsync(string version, DateTimeOffset expiresAt,
            Func<ImmutableArray<PublishedSnapshot>, CancellationToken, Task<ImmutableArray<PublishedSnapshot>>> check,
            CancellationToken token)
        {
            var proposed = await check(History, token);
            if (proposed.IsDefaultOrEmpty)
            {
                return false;
            }

            Released = proposed;
            return true;
        }

        public Task<bool> WithdrawAsync(string version, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Reviewer : ISnapshotDisclosureReviewer
    {
        public SnapshotDisclosureReview? Last { get; private set; }
        public SnapshotDisclosureChecks? Checks { get; set; }

        public Task<SnapshotDisclosureChecks?> CheckAsync(SnapshotDisclosureReview review, CancellationToken token)
        {
            Last = review;
            return Task.FromResult(Checks);
        }
    }

    private sealed class PublishedReader : IPublishedSnapshotReader
    {
        public PublishedSnapshot? Result { get; set; }
        public int Reads { get; private set; }
        public (string Version, string Period, string Slice) Request { get; private set; }

        public Task<PublishedSnapshot?> ReadAsync(string version, string periodId, string sliceId, CancellationToken token)
        {
            Reads++;
            Request = (version, periodId, sliceId);
            return Task.FromResult(Result);
        }
    }
}
