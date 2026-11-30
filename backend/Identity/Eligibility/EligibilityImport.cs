using HRConnect.Identity.Persistence;
using HRConnect.Identity.Sessions;
using Microsoft.Extensions.Options;

namespace HRConnect.Identity.Eligibility;

public interface IApprovedHrEligibilitySource
{
    /// <summary>Authenticates with the approved read-only HR credential and validates the provider schema and completeness proof for one pinned pilot snapshot. Fetches only employee identifier and eligibility plus snapshot metadata.</summary>
    ValueTask<HrEligibilityBatch?> ReadAsync(CancellationToken cancellationToken);
}

public sealed record HrEligibilityRow(string EmployeeId, bool Eligible);

public sealed record HrEligibilityBatch(long Revision, DateTimeOffset AsOf, bool Complete, int ExpectedCount,
    IReadOnlyList<HrEligibilityRow> Rows);

public sealed record EligibilitySnapshot(long Revision, DateTimeOffset AsOf, IReadOnlyList<HrEligibilityRow> Rows)
{
    public static bool IsFresh(DateTimeOffset? asOf, DateTimeOffset now, TimeSpan maximumAge) =>
        asOf is { } timestamp && timestamp <= now && now - timestamp < maximumAge;
}

public sealed class EligibilityImport(IApprovedHrEligibilitySource source, IIdentityStore store,
    IOptions<IdentityPilotOptions> options, TimeProvider clock)
{
    public async Task<bool> ImportAsync(CancellationToken cancellationToken)
    {
        var batch = await source.ReadAsync(cancellationToken);
        if (batch is not { Complete: true, Revision: > 0, Rows: not null }
            || batch.ExpectedCount < 0 || batch.Rows.Count != batch.ExpectedCount
            || !EligibilitySnapshot.IsFresh(batch.AsOf, clock.GetUtcNow(), options.Value.SnapshotMaximumAge))
        {
            return false;
        }

        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var staged = new List<HrEligibilityRow>(batch.ExpectedCount);
        foreach (var row in batch.Rows)
        {
            if (row is null || !CorporateSession.IsValidEmployeeId(row.EmployeeId) || !identifiers.Add(row.EmployeeId))
            {
                return false;
            }
            staged.Add(row);
        }

        return staged.Count == batch.ExpectedCount
            && await store.PublishAsync(new EligibilitySnapshot(batch.Revision, batch.AsOf, staged), cancellationToken);
    }
}

internal sealed class EligibilityImportWorker(IServiceScopeFactory scopes, IOptions<IdentityPilotOptions> options,
    TimeProvider clock, ILogger<EligibilityImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled || !settings.HasApprovedTiming)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await ImportOnceAsync(settings, stoppingToken);
            await Task.Delay(settings.ImportInterval, clock, stoppingToken);
        }
    }

    private async Task ImportOnceAsync(IdentityPilotOptions settings, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            if (!IdentityPilot.IsReady(services, settings))
            {
                return;
            }

            var import = services.GetRequiredService<EligibilityImport>();
            using var deadline = new CancellationTokenSource(settings.ImportInterval, clock);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            if (!await import.ImportAsync(attempt.Token))
            {
                ImportRejected(logger, null);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            ImportRejected(logger, null);
        }

        try
        {
            var asOf = await services.GetRequiredService<IIdentityStore>().ReadActiveTimestampAsync(cancellationToken);
            if (!EligibilitySnapshot.IsFresh(asOf, clock.GetUtcNow(), settings.SnapshotMaximumAge))
            {
                SnapshotUnavailable(logger, null);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            SnapshotUnavailable(logger, null);
        }
    }

    private static readonly Action<ILogger, Exception?> ImportRejected = LoggerMessage.Define(LogLevel.Warning,
        new EventId(1001, nameof(ImportRejected)), "Eligibility snapshot import failed or was rejected.");

    private static readonly Action<ILogger, Exception?> SnapshotUnavailable = LoggerMessage.Define(LogLevel.Warning,
        new EventId(1002, nameof(SnapshotUnavailable)), "Current eligibility snapshot could not be confirmed.");
}
