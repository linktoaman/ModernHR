using HRConnect.Grievance.Oversight;

internal static class ReportingTests
{
    private static readonly DateTimeOffset Submitted = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>FEAT-004 / run 17017d4258fb4681a105e863e47e04a3 / TASK-001 / AC-001: approved cutoffs distinguish receipts, staff events, missing events, and tier deadlines.</summary>
    public static async Task StagesOnlyApprovedMilestoneCountsAsync()
    {
        var policy = FixturePolicy();
        var clock = new ControlledClock { Now = policy.AsOf.AddMicroseconds(-1) };
        var workload = new FixtureWorkload(policy);
        var job = new ReportingCandidateJob(clock, workload, workload, workload);

        Check(!await job.StageAsync(policy.PeriodId, policy.SliceId, default) && workload.Reads == 0,
            "Candidates cannot be computed before the approved cutoff.");
        clock.Now = policy.AsOf;
        Check(!await job.StageAsync(policy.PeriodId, "unapproved", default) && workload.Reads == 0,
            "An unapproved period/slice pair must not read reporting facts.");
        Check(await job.StageAsync(policy.PeriodId, policy.SliceId, default) && workload.Reads == 1,
            "The approved workload reads one batch and stages a candidate.");
        var candidate = workload.Staged;
        Check(candidate is not null && candidate.PolicyVersion == policy.Version && candidate.AsOf == clock.Now,
            "Candidates retain their approved reporting version and cutoff.");
        Check(candidate!.Acknowledgment == new KpiCount(2, 5),
            "A submission receipt is not staff acknowledgment; overdue missing and late events are measured failures.");
        Check(candidate.ResolutionByTier["short"] == new KpiCount(1, 2)
            && candidate.ResolutionByTier["long"] == new KpiCount(1, 1),
            "Resolution at the deadline counts; overdue missing resolution fails; reclassifying uses the effective tier.");
        Check(candidate.CategoryCounts["fixture-category"] == 5 && candidate.CategoryCounts["fixture-empty"] is null,
            "Category counts describe the approved cohort and do not publish zero for absent data.");
    }

    /// <summary>FEAT-004 / run 17017d4258fb4681a105e863e47e04a3 / TASK-001 / AC-001: classification and not-yet-due or unclassified cases follow configured measurement rules.</summary>
    public static void AppliesApprovedMeasurementRules()
    {
        var policy = FixturePolicy() with { Classification = ClassificationBasis.FirstClassification };
        var first = KpiCalculator.Calculate(policy, FixtureFacts(policy.Classification))!;
        Check(first.ResolutionByTier["short"] == new KpiCount(1, 3) && first.ResolutionByTier["long"] is null,
            "A pinned original classification makes the reclassified resolution late and an open case due at cutoff is pending.");

        var effective = FixturePolicy() with { PendingResolution = PendingTreatment.DeferMetric };
        var facts = FixtureFacts(effective.Classification);
        var pending = KpiCalculator.Calculate(effective, facts)!;
        Check(pending.ResolutionByTier["long"] is null && pending.ResolutionByTier["short"] == new KpiCount(1, 2),
            "Deferral for a pending resolution affects only its tier.");
        var unclassified = KpiCalculator.Calculate(effective with { Unclassified = UnclassifiedTreatment.DeferResolution }, facts)!;
        Check(unclassified.ResolutionByTier.Values.All(count => count is null)
            && unclassified.Acknowledgment == new KpiCount(2, 5),
            "The approved unclassified rule can withhold resolution without changing acknowledgment.");

        var minimum = KpiCalculator.Calculate(FixturePolicy() with { MinimumPopulation = 2 }, facts)!;
        Check(minimum.ResolutionByTier["long"] is null && minimum.ResolutionByTier["short"] == new KpiCount(1, 2),
            "Insufficient populations are unavailable, not zero.");
        var overdue = facts[3];
        var noncompliance = KpiCalculator.Calculate(FixturePolicy(), [overdue])!;
        Check(noncompliance.Acknowledgment == new KpiCount(0, 1)
            && noncompliance.ResolutionByTier["short"] == new KpiCount(0, 1),
            "Zero within target is meaningful when overdue cases were actually measured.");
        Check(KpiCalculator.Calculate(FixturePolicy(), [overdue with { WorkflowPolicyVersion = "unapproved" }]) is null,
            "An unapproved workflow version cannot feed a candidate.");
    }

    private static ReportingPolicy FixturePolicy() => new("fixture-reporting-v1", "fixture-period", "fixture-slice",
        Submitted.AddHours(-1), Submitted.AddHours(2), Submitted.AddHours(8),
        new HashSet<string> { "fixture-category", "fixture-empty" }, new HashSet<string> { "fixture-workflow-v1" },
        new HashSet<string> { "short", "long" }, ClassificationBasis.EffectiveAtOutcome,
        UnclassifiedTreatment.ExcludeFromResolution, PendingTreatment.ExcludeFromMeasurement,
        PendingTreatment.ExcludeFromMeasurement, 1);

    private static ReportingFact[] FixtureFacts(ClassificationBasis classification)
    {
        var initial = new ReportingFact("fixture-category", "fixture-workflow-v1", Submitted.AddHours(1),
            null, null, null);
        var receiptOnly = Apply(initial, "Submitted", 0);
        var acknowledged = Apply(initial, "Acknowledged", 1);
        var shortTarget = new ResolutionTarget("short", Submitted.AddHours(3));
        var longTarget = new ResolutionTarget("long", Submitted.AddHours(8));
        var classified = Apply(acknowledged, "Classified", 2, shortTarget);
        var reclassified = Apply(classified, "Classified", 3, longTarget);
        var lateAck = Apply(initial, "Acknowledged", 2);
        return [receiptOnly, Apply(classified, "Resolved", 3), Apply(reclassified, "Resolved", 7),
            Apply(Apply(initial, "Classified", 2, shortTarget), "Closed", 4), Apply(lateAck, "Classified", 3, longTarget)];

        ReportingFact Apply(ReportingFact fact, string kind, int hour, ResolutionTarget? target = null) =>
            PublicationReportingFacts.ApplyMilestone(fact, kind, Submitted.AddHours(hour), target, classification);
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

    private sealed class FixtureWorkload(ReportingPolicy policy) : IApprovedReportingPolicies, IReportingFacts,
        IReportingCandidateWriter
    {
        public int Reads { get; private set; }
        public ReportingCandidate? Staged { get; private set; }

        public ReportingPolicy? FindEffective(string periodId, string sliceId, DateTimeOffset now) =>
            periodId == policy.PeriodId && sliceId == policy.SliceId ? policy : null;

        public Task<IReadOnlyList<ReportingFact>> ReadAsync(ReportingPolicy approvedPolicy, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<ReportingFact>>(FixtureFacts(approvedPolicy.Classification));
        }

        public Task StageAsync(ReportingCandidate candidate, CancellationToken token)
        {
            Staged = candidate;
            return Task.CompletedTask;
        }
    }
}
