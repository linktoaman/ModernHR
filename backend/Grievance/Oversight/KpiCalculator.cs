namespace HRConnect.Grievance.Oversight;

internal enum ClassificationBasis { Unspecified, FirstClassification, EffectiveAtOutcome }
internal enum UnclassifiedTreatment { Unspecified, ExcludeFromResolution, DeferResolution }
internal enum PendingTreatment { Unspecified, ExcludeFromMeasurement, DeferMetric }

internal sealed record ReportingPolicy(string Version, string PeriodId, string SliceId, DateTimeOffset StartsAt,
    DateTimeOffset EndsBefore, DateTimeOffset AsOf, IReadOnlySet<string> CategoryIds,
    IReadOnlySet<string> WorkflowPolicyVersions, IReadOnlySet<string> ResolutionTiers,
    ClassificationBasis Classification, UnclassifiedTreatment Unclassified, PendingTreatment PendingAcknowledgment,
    PendingTreatment PendingResolution, int MinimumPopulation)
{
    public bool Allows(string periodId, string sliceId, DateTimeOffset now) =>
        !string.IsNullOrWhiteSpace(Version) && !string.IsNullOrWhiteSpace(periodId) && !string.IsNullOrWhiteSpace(sliceId)
        && PeriodId == periodId && SliceId == sliceId && StartsAt < EndsBefore && EndsBefore <= AsOf && AsOf <= now
        && IsConfigured(CategoryIds) && IsConfigured(WorkflowPolicyVersions) && IsConfigured(ResolutionTiers)
        && Classification is ClassificationBasis.FirstClassification or ClassificationBasis.EffectiveAtOutcome
        && Unclassified is UnclassifiedTreatment.ExcludeFromResolution or UnclassifiedTreatment.DeferResolution
        && IsConfiguredPending(PendingAcknowledgment) && IsConfiguredPending(PendingResolution)
        && MinimumPopulation > 0;

    private static bool IsConfigured(IReadOnlySet<string> values) =>
        values.Count > 0 && !values.Any(string.IsNullOrWhiteSpace);

    private static bool IsConfiguredPending(PendingTreatment treatment) =>
        treatment is PendingTreatment.ExcludeFromMeasurement or PendingTreatment.DeferMetric;
}

internal interface IApprovedReportingPolicies
{
    ReportingPolicy? FindEffective(string periodId, string sliceId, DateTimeOffset now);
}

internal sealed record KpiCount(int WithinTarget, int Measured);

internal sealed record ReportingCandidate(string PolicyVersion, string PeriodId, string SliceId, DateTimeOffset AsOf,
    IReadOnlyDictionary<string, int?> CategoryCounts, KpiCount? Acknowledgment,
    IReadOnlyDictionary<string, KpiCount?> ResolutionByTier);

internal interface IReportingCandidateWriter
{
    Task StageAsync(ReportingCandidate candidate, CancellationToken token);
}

internal sealed class ReportingCandidateJob(TimeProvider clock, IApprovedReportingPolicies policies,
    IReportingFacts facts, IReportingCandidateWriter staging)
{
    public async Task<bool> StageAsync(string periodId, string sliceId, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var policy = policies.FindEffective(periodId, sliceId, now);
        if (policy is null || !policy.Allows(periodId, sliceId, now))
        {
            return false;
        }

        var batch = await facts.ReadAsync(policy, token);
        var candidate = KpiCalculator.Calculate(policy, batch);
        if (candidate is null)
        {
            return false;
        }

        await staging.StageAsync(candidate, token);
        return true;
    }
}

internal static class KpiCalculator
{
    public static ReportingCandidate? Calculate(ReportingPolicy policy, IReadOnlyList<ReportingFact> facts)
    {
        if (facts.Any(fact => !policy.CategoryIds.Contains(fact.CategoryId)
            || !policy.WorkflowPolicyVersions.Contains(fact.WorkflowPolicyVersion)
            || (fact.ResolutionTarget is { } target && !policy.ResolutionTiers.Contains(target.Tier))))
        {
            return null;
        }

        var categories = facts.ToLookup(fact => fact.CategoryId, StringComparer.Ordinal);
        var categoryCounts = policy.CategoryIds.ToDictionary(category => category, category =>
        {
            var count = categories[category].Count();
            return count >= policy.MinimumPopulation ? (int?)count : null;
        }, StringComparer.Ordinal);

        var resolution = facts.ToLookup(fact => fact.ResolutionTarget?.Tier, StringComparer.Ordinal);
        var deferResolution = policy.Unclassified == UnclassifiedTreatment.DeferResolution && resolution[null].Any();
        var resolutionByTier = policy.ResolutionTiers.ToDictionary(tier => tier, tier => deferResolution ? null :
            Count(resolution[tier].Select(fact => (fact.ResolutionTarget!.DueAt, fact.ResolvedAt)), policy.AsOf,
                policy.PendingResolution, policy.MinimumPopulation), StringComparer.Ordinal);

        return new(policy.Version, policy.PeriodId, policy.SliceId, policy.AsOf, categoryCounts,
            Count(facts.Select(fact => (fact.AcknowledgmentDueAt, fact.AcknowledgedAt)), policy.AsOf,
                policy.PendingAcknowledgment, policy.MinimumPopulation), resolutionByTier);
    }

    private static KpiCount? Count(IEnumerable<(DateTimeOffset DueAt, DateTimeOffset? CompletedAt)> milestones,
        DateTimeOffset asOf, PendingTreatment pending, int minimumPopulation)
    {
        var measured = 0;
        var withinTarget = 0;
        foreach (var (dueAt, completedAt) in milestones)
        {
            if (completedAt is { } completion && completion <= asOf)
            {
                measured++;
                if (completion <= dueAt)
                {
                    withinTarget++;
                }
            }
            else if (asOf > dueAt)
            {
                measured++;
            }
            else if (pending == PendingTreatment.DeferMetric)
            {
                return null;
            }
        }
        return measured >= minimumPopulation ? new(withinTarget, measured) : null;
    }
}
