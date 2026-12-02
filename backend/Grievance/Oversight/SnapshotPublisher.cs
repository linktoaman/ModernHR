using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Data;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HRConnect.Grievance.Oversight;

public enum SnapshotPublicationOutcome { Published, Withheld, Unconfirmed }

public sealed class SnapshotPublisher
{
    private readonly TimeProvider clock;
    private readonly Func<bool> pilotReady;
    private readonly IApprovedSnapshotReleases? approvals;
    private readonly ISnapshotDisclosureReviewer? reviewer;
    private readonly ISnapshotCandidateBatch candidates;
    private readonly ISnapshotJournal journal;
    private readonly ILogger<SnapshotPublisher> logger;

    internal SnapshotPublisher(TimeProvider clock, Func<bool> pilotReady, IApprovedSnapshotReleases? approvals,
        ISnapshotDisclosureReviewer? reviewer, ISnapshotCandidateBatch candidates, ISnapshotJournal journal,
        ILogger<SnapshotPublisher> logger)
    {
        this.clock = clock;
        this.pilotReady = pilotReady;
        this.approvals = approvals;
        this.reviewer = reviewer;
        this.candidates = candidates;
        this.journal = journal;
        this.logger = logger;
    }

    public async Task<SnapshotPublicationOutcome> PublishAsync(CancellationToken token)
    {
        try
        {
            var outcome = await PublishCoreAsync(token);
            if (outcome == SnapshotPublicationOutcome.Published)
            {
                logger.LogInformation("Oversight publication committed.");
            }
            else
            {
                logger.LogInformation("Oversight publication not committed.");
            }

            return outcome;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning("Oversight publication outcome unconfirmed.");
            return SnapshotPublicationOutcome.Unconfirmed;
        }
    }

    public async Task<bool> WithdrawAsync(string version, CancellationToken token)
    {
        try
        {
            if (!SuppressionPolicy.IsId(version) || !await journal.WithdrawAsync(version, token))
            {
                return false;
            }

            logger.LogInformation("Oversight withdrawal committed.");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning("Oversight withdrawal outcome unconfirmed.");
            return false;
        }
    }

    private async Task<SnapshotPublicationOutcome> PublishCoreAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        if (reviewer is null || !pilotReady() || approvals?.Current(now) is not { } configured
            || !SuppressionPolicy.Allows(configured, now))
        {
            return SnapshotPublicationOutcome.Withheld;
        }

        var approval = configured with { Views = configured.Views.Select(Freeze).ToImmutableArray() };
        var staged = (await candidates.StageAsync(approval, now, token)).Select(candidate => candidate with
        {
            CategoryCounts = candidate.CategoryCounts.ToFrozenDictionary(StringComparer.Ordinal),
            ResolutionByTier = candidate.ResolutionByTier.ToFrozenDictionary(StringComparer.Ordinal)
        }).ToImmutableArray();
        var proposed = SuppressionPolicy.Project(approval, staged, clock.GetUtcNow());
        if (proposed.IsDefaultOrEmpty)
        {
            return SnapshotPublicationOutcome.Withheld;
        }

        var published = await journal.TryPublishAsync(approval.Version, approval.ExpiresAt, async (history, cancellation) =>
        {
            var checks = await reviewer.CheckAsync(new(approval, staged, proposed, history), cancellation);
            var checkedAt = clock.GetUtcNow();
            if (checks?.Passed == true && pilotReady() && approval.ExpiresAt > checkedAt
                && approvals?.Current(checkedAt) is { } current && current.Version == approval.Version
                && SuppressionPolicy.Allows(current, checkedAt))
            {
                return proposed;
            }

            return default;
        }, token);
        return published ? SnapshotPublicationOutcome.Published : SnapshotPublicationOutcome.Withheld;
    }

    private static SnapshotViewApproval Freeze(SnapshotViewApproval view) => view with
    {
        Reporting = view.Reporting with
        {
            CategoryIds = view.Reporting.CategoryIds.ToFrozenSet(StringComparer.Ordinal),
            WorkflowPolicyVersions = view.Reporting.WorkflowPolicyVersions.ToFrozenSet(StringComparer.Ordinal),
            ResolutionTiers = view.Reporting.ResolutionTiers.ToFrozenSet(StringComparer.Ordinal)
        }
    };
}

public static class SnapshotPublicationServices
{
    public static IServiceCollection AddSnapshotPublication(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetConnectionString("SnapshotPublicationInput") is not { Length: > 0 } input
            || configuration.GetConnectionString("SnapshotPublicationStore") is not { Length: > 0 } output)
        {
            return services;
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ISnapshotCandidateBatch>(_ => new SnapshotCandidateBatch(SnapshotDatabase.Create(input)));
        services.AddSingleton<ISnapshotJournal>(_ => new SnapshotStore(SnapshotDatabase.Create(output)));
        services.AddScoped(provider => new SnapshotPublisher(provider.GetRequiredService<TimeProvider>(),
            () => provider.GetRequiredService<IOptions<PilotConfiguration>>().Value
                .AllowsAccess(provider.GetService<IPilotIntegrationReadiness>()),
            provider.GetService<IApprovedSnapshotReleases>(), provider.GetService<ISnapshotDisclosureReviewer>(),
            provider.GetRequiredService<ISnapshotCandidateBatch>(), provider.GetRequiredService<ISnapshotJournal>(),
            provider.GetRequiredService<ILogger<SnapshotPublisher>>()));
        return services;
    }
}

internal interface ISnapshotCandidateBatch
{
    Task<ImmutableArray<ReportingCandidate>> StageAsync(SnapshotReleaseApproval approval, DateTimeOffset now,
        CancellationToken token);
}

internal sealed class SnapshotCandidateBatch(NpgsqlDataSource input) : ISnapshotCandidateBatch, IAsyncDisposable
{
    public async Task<ImmutableArray<ReportingCandidate>> StageAsync(SnapshotReleaseApproval approval, DateTimeOffset now,
        CancellationToken token)
    {
        await using var connection = await input.OpenConnectionAsync(token);
        await using var snapshot = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, snapshot))
        {
            await readOnly.ExecuteNonQueryAsync(token);
        }

        var batch = new CandidateBuffer(approval, now);
        var job = new ReportingCandidateJob(batch, batch, new PublicationReportingFacts(snapshot), batch);
        foreach (var view in approval.Views)
        {
            if (!await job.StageAsync(view.Reporting.PeriodId, view.Reporting.SliceId, token))
            {
                return [];
            }
        }

        await snapshot.CommitAsync(token);
        return batch.Staged.ToImmutable();
    }

    public ValueTask DisposeAsync() => input.DisposeAsync();

    private sealed class CandidateBuffer(SnapshotReleaseApproval approval, DateTimeOffset asOf)
        : TimeProvider, IApprovedReportingPolicies, IReportingCandidateWriter
    {
        public ImmutableArray<ReportingCandidate>.Builder Staged { get; } = ImmutableArray.CreateBuilder<ReportingCandidate>();

        public override DateTimeOffset GetUtcNow() => asOf;

        public ReportingPolicy? FindEffective(string periodId, string sliceId, DateTimeOffset now) =>
            approval.Views.FirstOrDefault(view => view.Reporting.PeriodId == periodId && view.Reporting.SliceId == sliceId)
                ?.Reporting;

        public Task StageAsync(ReportingCandidate candidate, CancellationToken token)
        {
            Staged.Add(candidate);
            return Task.CompletedTask;
        }
    }
}
