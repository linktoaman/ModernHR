using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Oversight;
using HRConnect.Grievance.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

internal static partial class StaffLifecycleTests
{
    private const string EmptyCategory = "fixture-empty";
    private const string EmptyTier = "fixture-unused-tier";
    private const string SnapshotPath = "oversight/snapshots?";
    private const string UnavailableSnapshot = "{\"code\":\"snapshot_unavailable\"}";

    /// <summary>17017d4258fb4681a105e863e47e04a3 TASK-004 AC-006: verifies small counts, rate complements and the serialized allowlist.</summary>
    public static void OversightProjection()
    {
        var cutoff = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var view = OversightView("fixture-window", "fixture-all", cutoff.AddDays(-1), cutoff, cutoff);
        var release = new SnapshotReleaseApproval("fixture-projection", cutoff.AddDays(1), 5, [view]);
        var candidate = new ReportingCandidate(view.Reporting.Version, view.Reporting.PeriodId, view.Reporting.SliceId,
            cutoff, new Dictionary<string, int?> { [Category] = 12, [EmptyCategory] = 4 }, new(8, 12),
            new Dictionary<string, KpiCount?> { [Complexity] = new(4, 12), [EmptyTier] = new(5, 10) });

        var projection = SuppressionPolicy.Project(release, [candidate], cutoff).Single();
        AssertPublished(JsonSerializer.SerializeToElement(projection, JsonSerializerOptions.Web), release, view,
            category: 12, acknowledgment: null, resolution: null, otherResolution: 50);
        Require(SuppressionPolicy.Project(release, [candidate with { Acknowledgment = new(13, 12) }], cutoff)
            .IsDefaultOrEmpty, "An invalid denominator must withhold the release set.");
        Require(SuppressionPolicy.Project(release, [candidate], release.ExpiresAt).IsDefaultOrEmpty,
            "An expired release must not be projected.");
    }

    /// <summary>17017d4258fb4681a105e863e47e04a3 TASK-004 AC-006: verifies receipt, overdue and pending KPI populations at the cutoff.</summary>
    public static void OversightKpiPopulation()
    {
        var cutoff = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        var view = OversightView("fixture-window", "fixture-all", cutoff.AddDays(-1), cutoff, cutoff);
        var due = cutoff.AddHours(-1);
        var receiptOnly = new ReportingFact(Category, Version, due, null, null, null);
        var overdueOpen = receiptOnly with { ResolutionTarget = new(Complexity, due) };
        var onTime = overdueOpen with { AcknowledgedAt = due, ResolvedAt = due };
        var pending = receiptOnly with { AcknowledgmentDueAt = cutoff, ResolutionTarget = new(Complexity, cutoff) };

        var result = KpiCalculator.Calculate(view.Reporting, [receiptOnly, overdueOpen, onTime, pending]);
        Require(result is not null && result.CategoryCounts[Category] == 4
            && result.Acknowledgment == new KpiCount(1, 3)
            && result.ResolutionByTier[Complexity] == new KpiCount(1, 2)
            && result.ResolutionByTier[EmptyTier] is null,
            "Receipts are not acknowledgments, overdue open cases count and deadlines at cutoff are still pending.");
    }

    private static SnapshotViewApproval OversightView(string period, string slice, DateTimeOffset start,
        DateTimeOffset end, DateTimeOffset cutoff, bool onlyPrimary = false) => new(
        new("fixture-measurement", period, slice, start, end, cutoff,
            onlyPrimary ? new HashSet<string> { Category } : new HashSet<string> { Category, EmptyCategory },
            new HashSet<string> { Version }, new HashSet<string> { Complexity, EmptyTier },
            ClassificationBasis.EffectiveAtOutcome, UnclassifiedTreatment.ExcludeFromResolution,
            PendingTreatment.ExcludeFromMeasurement, PendingTreatment.ExcludeFromMeasurement, 1),
        onlyPrimary ? [new(Category, "Synthetic category")] :
            [new(Category, "Synthetic category"), new(EmptyCategory, "Synthetic empty category")],
        "Staff acknowledgment", [new(Complexity, "Synthetic complexity"), new(EmptyTier, "Synthetic unused tier")]);

    private static string Query(SnapshotViewApproval view) =>
        $"{SnapshotPath}periodId={view.Reporting.PeriodId}&sliceId={view.Reporting.SliceId}";

    private static void AssertPublished(JsonElement body, SnapshotReleaseApproval approval, SnapshotViewApproval view,
        int category, int? acknowledgment, int? resolution, int? otherResolution = null)
    {
        Fields(body, ["periodId", "sliceId", "version", "categories", "acknowledgment", "resolution"]);
        Require(body.GetProperty("periodId").GetString() == view.Reporting.PeriodId
            && body.GetProperty("sliceId").GetString() == view.Reporting.SliceId
            && body.GetProperty("version").GetString() == approval.Version, "Unexpected publication metadata.");
        var categories = body.GetProperty("categories").EnumerateArray().ToArray();
        var tiers = body.GetProperty("resolution").EnumerateArray().ToArray();
        Require(categories.Length == view.Categories.Length && tiers.Length == view.ResolutionTiers.Length,
            "Unexpected published measure population.");
        for (var index = 0; index < categories.Length; index++)
        {
            AssertMeasure(categories[index], view.Categories[index], view.Categories[index].Id == Category ? category : null);
        }
        AssertMeasure(body.GetProperty("acknowledgment"), new("acknowledgment", view.AcknowledgmentLabel), acknowledgment);
        AssertMeasure(tiers[0], view.ResolutionTiers[0], resolution);
        AssertMeasure(tiers[1], view.ResolutionTiers[1], otherResolution);
    }

    private static void AssertMeasure(JsonElement measure, SnapshotLabel label, int? expected)
    {
        Fields(measure, ["id", "label", "value", "suppressed"]);
        Require(measure.GetProperty("id").GetString() == label.Id && measure.GetProperty("label").GetString() == label.Label
            && measure.GetProperty("suppressed").GetBoolean() == (expected is null), "Unexpected measure metadata.");
        var value = measure.GetProperty("value");
        Require(expected is int released ? value.GetInt32() == released : value.ValueKind == JsonValueKind.Null,
            "Only released values may be serialized.");
    }

    private sealed class FixtureApproval : IApprovedSnapshotReleases
    {
        public SnapshotReleaseApproval? Value { get; set; }
        public SnapshotReleaseApproval? Current(DateTimeOffset now) => Value;
    }

    private sealed class FixturePrivacyReview : ISnapshotDisclosureReviewer
    {
        public SnapshotDisclosureReview? Evidence { get; private set; }
        public SnapshotDisclosureChecks? Decision { get; private set; }

        public Task<SnapshotDisclosureChecks?> CheckAsync(SnapshotDisclosureReview review, CancellationToken token)
        {
            Evidence = review;
            var proposed = review.Proposed.Select(CategoryCount).ToArray();
            var minimum = review.Approval.MinimumGroupSize;
            bool SafeDifference(int left, int right) => left == right || Math.Abs(left - right) >= minimum;

            Decision = new(true,
                proposed.All(value => proposed.All(other => SafeDifference(value, other))),
                proposed.All(value => review.PriorReleases.All(prior => SafeDifference(value, CategoryCount(prior)))),
                true);
            return Task.FromResult<SnapshotDisclosureChecks?>(Decision);
        }

        private static int CategoryCount(PublishedSnapshot snapshot) =>
            snapshot.Categories.Single(measure => measure.Id == Category).Value!.Value;
    }

    private sealed partial class Fixture
    {
        private readonly FixtureApproval oversightApproval = new();
        private readonly FixturePrivacyReview privacy = new();
        private string? oversightInput;
        private string? oversightJournal;

        private void RegisterOversightFixture(WebApplicationBuilder builder, string runtimeConnection, string adminConnection)
        {
            oversightInput = Environment.GetEnvironmentVariable("HRCONNECT_OVERSIGHT_TEST_INPUT");
            oversightJournal = Environment.GetEnvironmentVariable("HRCONNECT_OVERSIGHT_TEST_WRITER");
            var read = Environment.GetEnvironmentVariable("HRCONNECT_OVERSIGHT_TEST_READER");
            if (new[] { oversightInput, oversightJournal, read }.All(string.IsNullOrWhiteSpace)) return;

            var endpoints = new[] { runtimeConnection, adminConnection, oversightInput, oversightJournal, read };
            Require(endpoints.All(value => !string.IsNullOrWhiteSpace(value)), "All five disposable database connections are required.");
            var settings = endpoints.Select(value => new NpgsqlConnectionStringBuilder(value)).ToArray();
            var first = settings[0];
            Require(settings.All(value => value.Host == first.Host && value.Port == first.Port && value.Database == first.Database)
                && settings.Select(value => value.Username).Distinct().Count() == settings.Length,
                "Use distinct fixture credentials on the same disposable database.");
            builder.Services.AddSingleton<IApprovedSnapshotReleases>(oversightApproval);
            builder.Services.AddSingleton<IPublishedSnapshotReader>(_ => new PublishedSnapshotReader(SnapshotDatabase.Create(read!)));
        }

        /// <summary>
        /// 17017d4258fb4681a105e863e47e04a3 TASK-004 AC-006: checks committed KPI populations, disclosure history and HTTP denial.
        /// Apply migrations 001–007 to an empty disposable database; follow the staff fixture setup and supply
        /// HRCONNECT_OVERSIGHT_TEST_INPUT, HRCONNECT_OVERSIGHT_TEST_WRITER and HRCONNECT_OVERSIGHT_TEST_READER
        /// using the respective TLS-verified roles. Assertions record the synthetic review disposition and history.
        /// Real Privacy disposition must be recorded in the restricted enablement record against the exact release,
        /// policy revision and observed results. Fixture checks do not resolve PRD OQ-002/006 or ARC-OQ-004/007.
        /// </summary>
        public async Task OversightPublicationAsync()
        {
            if (string.IsNullOrWhiteSpace(oversightInput) || string.IsNullOrWhiteSpace(oversightJournal))
            {
                Console.WriteLine("Oversight publication integration skipped: configure the disposable publication credentials.");
                return;
            }

            var start = Clock.Now.AddDays(1);
            Clock.Now = start;
            var caseKeys = await CommitOversightWorkflowsAsync();
            var cutoff = start.AddHours(4);
            Clock.Now = cutoff;
            var all = OversightView("fixture-window", "fixture-all", start, start.AddHours(1), cutoff);
            var overlap = OversightView("fixture-overlap", "fixture-primary", start.AddMinutes(-1), start.AddHours(2),
                cutoff, onlyPrimary: true);
            var expiry = DateTimeOffset.UtcNow.AddDays(2);
            if (expiry <= cutoff) expiry = cutoff.AddDays(2);
            var approval = new SnapshotReleaseApproval("fixture-v1", expiry, 2, [all, overlap]);
            oversightApproval.Value = approval;

            await using var candidates = new SnapshotCandidateBatch(SnapshotDatabase.Create(oversightInput));
            await using var store = new SnapshotStore(SnapshotDatabase.Create(oversightJournal));
            var publisher = new SnapshotPublisher(Clock, () => true, oversightApproval, privacy, candidates, store,
                NullLogger<SnapshotPublisher>.Instance);
            var missing = await SendAsync("oversight", Query(all));
            Require(missing == (HttpStatusCode.NotFound, UnavailableSnapshot, "no-store"), "Missing data must be opaque.");
            Require(await publisher.PublishAsync(default) == SnapshotPublicationOutcome.Published, "Safe fixture release must commit.");
            Require(privacy.Decision?.Passed == true && privacy.Evidence is { PriorReleases.IsEmpty: true },
                "Record the fixture Privacy approval of the exact first release.");
            foreach (var candidate in privacy.Evidence!.Candidates)
            {
                Require(candidate.CategoryCounts[Category] == 5 && candidate.Acknowledgment == new KpiCount(3, 5)
                    && candidate.ResolutionByTier[Complexity] == new KpiCount(2, 4)
                    && candidate.ResolutionByTier[EmptyTier] is null,
                    "Receipts are not staff acknowledgments and overdue open cases belong in the measured populations.");
            }

            foreach (var actor in new[] { "oversight", "oversight-staff" })
            {
                foreach (var view in approval.Views)
                {
                    var response = await SendAsync(actor, Query(view));
                    AssertPublished(Json(response, HttpStatusCode.OK, "published snapshot"), approval, view, 5, 60, 50);
                    Require(response.Cache == "no-store" && caseKeys.All(key => !response.Body.Contains(key.ToString()))
                        && !response.Body.Contains("Synthetic restricted facts") && !response.Body.Contains("Synthetic private resolution"),
                        "Published JSON must not cache or include case keys or narratives.");
                }
            }
            await AssertOversightBoundariesAsync(all, caseKeys[0]);

            Clock.Now = cutoff.AddMinutes(1);
            await SubmitAsync("anonymous", "no");
            Clock.Now = cutoff.AddHours(1);
            var widened = OversightView("fixture-expanded", "fixture-primary", start, Clock.Now, Clock.Now, onlyPrimary: true);
            var uncheckedRelease = approval with { Version = "fixture-v2", Views = [all, widened] };
            oversightApproval.Value = uncheckedRelease;
            Require(await publisher.PublishAsync(default) == SnapshotPublicationOutcome.Withheld
                && privacy.Decision is { FiltersAndPeriods: false, PriorReleases: false }
                && privacy.Evidence!.PriorReleases.Length == approval.Views.Length
                && await SendAsync("oversight", Query(all)) == missing && await SendAsync("oversight", Query(widened)) == missing,
                "A one-case complement across period/filter combinations must block every view without falling back.");

            oversightApproval.Value = approval;
            Require(await publisher.WithdrawAsync(approval.Version, default) && await SendAsync("oversight", Query(all)) == missing,
                "Withdrawal must make the version indistinguishable from missing.");

            oversightApproval.Value = uncheckedRelease with { Version = "fixture-v3", Views = [widened] };
            Require(await publisher.PublishAsync(default) == SnapshotPublicationOutcome.Withheld
                && privacy.Decision is { FiltersAndPeriods: true, PriorReleases: false }
                && privacy.Evidence!.PriorReleases.All(prior => prior.Version == approval.Version)
                && await SendAsync("oversight", Query(widened)) == missing,
                "A safe-in-isolation view cannot disclose a one-case change against a withdrawn version.");

            var expiring = approval with { Version = "fixture-v4" };
            oversightApproval.Value = expiring;
            Require(await publisher.PublishAsync(default) == SnapshotPublicationOutcome.Published
                && (await SendAsync("oversight", Query(all))).Status == HttpStatusCode.OK, "The unchanged safe set may publish.");
            Clock.Now = expiring.ExpiresAt;
            Require(await SendAsync("oversight", Query(all)) == missing, "Expiry at the clock boundary must deny a stored snapshot.");
        }

        private async Task<ImmutableArray<Guid>> CommitOversightWorkflowsAsync()
        {
            var submitted = Clock.Now;
            var keys = ImmutableArray.CreateBuilder<Guid>();
            for (var index = 0; index < 5; index++) keys.Add(await SubmitAsync("anonymous", "no"));
            for (var index = 0; index < 4; index++)
            {
                Clock.Now = submitted.AddMinutes(index == 3 ? 11 : 5);
                var key = keys[index];
                await ActAsync("hr", key, "confirmTriage", input => input with { Priority = Priority });
                await ActAsync("hr", key, "assign", input => input with { Owner = Adapters.Reference("hr") });
                await ActAsync("hr", key, "acknowledge");
                await ActAsync("hr", key, "classify", input => input with { Complexity = Complexity });
                if (index < 2)
                {
                    await ActAsync("hr", key, "close", input => input with { InternalResolution = "Synthetic private resolution" });
                }
            }
            return keys.ToImmutable();
        }

        private async Task AssertOversightBoundariesAsync(SnapshotViewApproval view, Guid known)
        {
            var valid = Query(view);
            foreach (var (actor, status) in new[] { ("signed-out", HttpStatusCode.Unauthorized),
                ("reporter", HttpStatusCode.Forbidden), ("hr", HttpStatusCode.Forbidden),
                ("operator", HttpStatusCode.Forbidden), ("oversight-operator", HttpStatusCode.Forbidden) })
            {
                Require((await SendAsync(actor, valid)).Status == status, $"Unexpected oversight access for {actor}.");
            }

            foreach (var invalid in new[] { SnapshotPath, valid + "&caseId=" + known, valid + "&sliceId=fixture-all",
                SnapshotPath + "periodId=invalid%20period&sliceId=fixture-all",
                SnapshotPath + "periodId=unapproved&sliceId=fixture-all",
                SnapshotPath + "periodId=fixture-window&sliceId=fixture-primary" })
            {
                var response = await SendAsync("oversight", invalid);
                Require(response == (HttpStatusCode.BadRequest, "{\"code\":\"unsupported_snapshot_filter\"}", "no-store"),
                    "Invalid filters must not echo identifiers or reveal data.");
            }

            var unknown = Guid.NewGuid();
            foreach (var prefix in new[] { "employee/cases/", "staff/cases/" })
            {
                await SameAsync("oversight", prefix + known, prefix + unknown, HttpStatusCode.Forbidden);
            }
            var request = new StaffActionRequest("acknowledge", 0, Guid.NewGuid());
            var denied = await SendAsync("oversight", CasePath(known) + "/actions", JsonContent.Create(request));
            Require(denied.Status == HttpStatusCode.Forbidden && denied == await SendAsync("oversight",
                CasePath(unknown) + "/actions", JsonContent.Create(request)), "Oversight must not act on case keys.");
        }
    }
}
