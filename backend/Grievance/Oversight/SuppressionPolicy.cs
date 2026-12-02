using System.Collections.Immutable;

namespace HRConnect.Grievance.Oversight;

public sealed record SnapshotLabel(string Id, string Label);

public sealed record SnapshotViewApproval(ReportingPolicy Reporting, ImmutableArray<SnapshotLabel> Categories,
    string AcknowledgmentLabel, ImmutableArray<SnapshotLabel> ResolutionTiers);

public sealed record SnapshotReleaseApproval(string Version, DateTimeOffset ExpiresAt, int MinimumGroupSize,
    ImmutableArray<SnapshotViewApproval> Views);

public interface IApprovedSnapshotReleases
{
    SnapshotReleaseApproval? Current(DateTimeOffset now);
}

public sealed record PublishedMeasure(string Id, string Label, int? Value, bool Suppressed);

public sealed record PublishedSnapshot(string PeriodId, string SliceId, string Version,
    ImmutableArray<PublishedMeasure> Categories, PublishedMeasure Acknowledgment,
    ImmutableArray<PublishedMeasure> Resolution);

public sealed record SnapshotDisclosureReview(SnapshotReleaseApproval Approval,
    ImmutableArray<ReportingCandidate> Candidates, ImmutableArray<PublishedSnapshot> Proposed,
    ImmutableArray<PublishedSnapshot> PriorReleases);

public sealed record SnapshotDisclosureChecks(bool RelatedMeasures, bool FiltersAndPeriods, bool PriorReleases,
    bool LabelsAndPresentation)
{
    internal bool Passed => RelatedMeasures && FiltersAndPeriods && PriorReleases && LabelsAndPresentation;
}

public interface ISnapshotDisclosureReviewer
{
    Task<SnapshotDisclosureChecks?> CheckAsync(SnapshotDisclosureReview review, CancellationToken token);
}

internal static class SuppressionPolicy
{
    public static bool IsId(string? value) => value is { Length: > 0 and <= 64 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    public static bool Allows(SnapshotReleaseApproval release, DateTimeOffset now) =>
        IsId(release.Version) && release.ExpiresAt > now && release.MinimumGroupSize >= 2
        && !release.Views.IsDefaultOrEmpty
        && release.Views.Select(view => (view.Reporting.PeriodId, view.Reporting.SliceId)).Distinct().Count()
            == release.Views.Length
        && release.Views.All(view => IsId(view.Reporting.PeriodId) && IsId(view.Reporting.SliceId)
            && view.Reporting.Allows(view.Reporting.PeriodId, view.Reporting.SliceId, now)
            && release.MinimumGroupSize >= view.Reporting.MinimumPopulation
            && ValidLabels(view.Categories, view.Reporting.CategoryIds)
            && ValidLabel(view.AcknowledgmentLabel)
            && ValidLabels(view.ResolutionTiers, view.Reporting.ResolutionTiers));

    public static ImmutableArray<PublishedSnapshot> Project(SnapshotReleaseApproval release,
        ImmutableArray<ReportingCandidate> candidates, DateTimeOffset now)
    {
        if (!Allows(release, now) || candidates.Length != release.Views.Length)
        {
            return default;
        }

        var snapshots = ImmutableArray.CreateBuilder<PublishedSnapshot>(release.Views.Length);
        foreach (var view in release.Views)
        {
            var policy = view.Reporting;
            var matching = candidates.Where(item => item.PeriodId == policy.PeriodId && item.SliceId == policy.SliceId)
                .Take(2).ToArray();
            if (matching is not [var candidate] || candidate.PolicyVersion != policy.Version
                || candidate.AsOf != policy.AsOf
                || !policy.CategoryIds.SetEquals(candidate.CategoryCounts.Keys)
                || !policy.ResolutionTiers.SetEquals(candidate.ResolutionByTier.Keys)
                || candidate.CategoryCounts.Values.Any(value => value < 0)
                || !ValidCount(candidate.Acknowledgment) || !candidate.ResolutionByTier.Values.All(ValidCount))
            {
                return default;
            }

            var minimum = release.MinimumGroupSize;
            var categories = view.Categories.Select(label =>
            {
                var count = candidate.CategoryCounts[label.Id];
                return Measure(label, count >= minimum ? count : null);
            }).ToImmutableArray();
            var acknowledgment = Measure(new("acknowledgment", view.AcknowledgmentLabel),
                Percentage(candidate.Acknowledgment, minimum));
            var resolution = view.ResolutionTiers.Select(label => Measure(label,
                Percentage(candidate.ResolutionByTier[label.Id], minimum))).ToImmutableArray();
            snapshots.Add(new(policy.PeriodId, policy.SliceId, release.Version, categories, acknowledgment, resolution));
        }

        return snapshots.MoveToImmutable();
    }

    private static bool ValidLabels(ImmutableArray<SnapshotLabel> labels, IReadOnlySet<string> ids) =>
        !labels.IsDefaultOrEmpty && labels.Length == ids.Count && ids.SetEquals(labels.Select(label => label.Id))
        && labels.All(label => IsId(label.Id) && ValidLabel(label.Label))
        && labels.Select(label => label.Label).Distinct(StringComparer.Ordinal).Count() == labels.Length;

    private static bool ValidLabel(string? label) => label is { Length: > 0 and <= 120 }
        && !string.IsNullOrWhiteSpace(label) && !label.Any(char.IsControl);

    private static bool ValidCount(KpiCount? count) => count is null
        || (count.WithinTarget >= 0 && count.Measured >= count.WithinTarget);

    private static int? Percentage(KpiCount? count, int minimum)
    {
        if (count is null || count.WithinTarget < minimum || count.Measured - count.WithinTarget < minimum)
        {
            return null;
        }

        var percentage = (int)Math.Round(100m * count.WithinTarget / count.Measured, MidpointRounding.ToEven);
        return percentage is > 0 and < 100 ? percentage : null;
    }

    private static PublishedMeasure Measure(SnapshotLabel label, int? value) =>
        new(label.Id, label.Label, value, value is null);
}
