using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;

namespace HRConnect.Grievance.Oversight;

internal sealed class OversightReadLog;

internal static class OversightApi
{
    public static void AddOversightSnapshots(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetConnectionString("OversightSnapshots") is { Length: > 0 } connection)
        {
            services.AddSingleton<IPublishedSnapshotReader>(_ => new PublishedSnapshotReader(SnapshotDatabase.Create(connection)));
        }
    }

    public static void MapOversightSnapshots(this RouteGroupBuilder oversight) =>
        oversight.MapGet("/snapshots", ReadAsync);

    internal static async Task<IResult> ReadAsync(HttpContext context, TimeProvider clock)
    {
        try
        {
            return await ReadPublishedAsync(context, clock);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            context.RequestServices.GetRequiredService<ILogger<OversightReadLog>>()
                .LogWarning("Oversight snapshot read failed.");
            return Unavailable();
        }
    }

    private static async Task<IResult> ReadPublishedAsync(HttpContext context, TimeProvider clock)
    {
        var query = context.Request.Query;
        if (query.Count != 2 || query.Keys.Any(key => key is not ("periodId" or "sliceId"))
            || !query.TryGetValue("periodId", out var period) || period.Count != 1 || !SuppressionPolicy.IsId(period[0])
            || !query.TryGetValue("sliceId", out var slice) || slice.Count != 1 || !SuppressionPolicy.IsId(slice[0]))
        {
            return Unsupported();
        }

        var services = context.RequestServices;
        var now = clock.GetUtcNow();
        var approvals = services.GetService<IApprovedSnapshotReleases>();
        var approval = approvals?.Current(now);
        if (approval is null || !SuppressionPolicy.Allows(approval, now))
        {
            return Unavailable();
        }

        if (!approval.Views.Any(view => view.Reporting.PeriodId == period[0] && view.Reporting.SliceId == slice[0]))
        {
            return Unsupported();
        }

        var reader = services.GetService<IPublishedSnapshotReader>();
        var snapshot = reader is null ? null : await reader.ReadAsync(approval.Version, period[0]!, slice[0]!,
            context.RequestAborted);
        var readAt = clock.GetUtcNow();
        return snapshot is not null && snapshot.Version == approval.Version && snapshot.PeriodId == period[0]
            && snapshot.SliceId == slice[0] && approval.ExpiresAt > readAt
            && approvals?.Current(readAt) is { } current && current.Version == approval.Version
            && SuppressionPolicy.Allows(current, readAt)
            && current.Views.Any(view => view.Reporting.PeriodId == period[0] && view.Reporting.SliceId == slice[0])
            ? Results.Ok(snapshot) : Unavailable();
    }

    private static IResult Unsupported() => Results.BadRequest(new ApiError("unsupported_snapshot_filter"));

    private static IResult Unavailable() => Results.NotFound(new ApiError("snapshot_unavailable"));
}
