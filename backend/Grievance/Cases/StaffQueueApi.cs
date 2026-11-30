using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HRConnect.Grievance.Cases;

internal sealed record StaffQueueItem(Guid CaseId, string Queue, Guid? Owner, string CategoryId, string? Priority,
    DateTimeOffset SubmittedAt, long Revision);

internal sealed record StaffQueuePage(long Total, IReadOnlyList<StaffQueueItem> Items);

internal sealed record StaffDetail(Guid CaseId, string Queue, Guid? Owner, string? Priority, long Revision, bool Closed,
    bool Conflict, string CategoryId, string Mode, DateTimeOffset SubmittedAt, string? SuggestedRoute, string[] Flags,
    Dictionary<string, string> Answers, string? NamedReporter);

internal sealed record StaffAssignment(Guid CaseId, string Queue, Guid? Owner, string? Priority, long Revision);

public interface IStaffEvidenceUpload
{
    Task<StaffEvidenceReceipt?> StageAsync(Guid caseId, HttpRequest request, NpgsqlTransaction transaction,
        CancellationToken cancellationToken);
}

public enum StaffEvidenceStatus { Pending, Available, Failed }

public sealed record StaffEvidenceReceipt(Guid EvidenceId, StaffEvidenceStatus Status);

internal static class StaffQueueApi
{
    public static void AddStaffQueues(this IServiceCollection services, IConfiguration configuration)
    {
        var intake = configuration.GetSection("Intake:Policy").Get<IntakePolicy>() ?? new();
        var policy = configuration.GetSection("Staff:Policy").Get<StaffPolicy>() ?? new();
        services.AddScoped(provider => new StaffAccess(provider.GetRequiredService<IOptions<PilotConfiguration>>().Value,
            intake, provider.GetRequiredService<IntakeRules>(), policy, provider.GetService<ICurrentStaffDirectory>()));
        if (!string.IsNullOrEmpty(configuration.GetConnectionString("Grievance")))
        {
            services.AddScoped<PostgresCaseStore>();
            services.TryAddScoped<ICaseEvidenceAccess>(provider => provider.GetRequiredService<PostgresCaseStore>());
            services.TryAddScoped<IRestrictedAudit>(provider => provider.GetRequiredService<PostgresCaseStore>());
        }
    }

    public static void MapStaffQueues(this RouteGroupBuilder staff)
    {
        staff.MapGet("/queues", (HttpContext context, string? status, string? search, int? offset, int? limit) =>
            WithRuntimeAsync(context, async store =>
            {
                if (status is not (null or "open" or "closed") || search?.Length > 128 || offset is < 0
                    || limit is < 1 or > 100)
                {
                    return Results.BadRequest(new ApiError("invalid_queue_query"));
                }
                var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
                var page = await store.StaffQueueAsync(StaffAccess.ActorReference(context.User), status == "closed",
                    term, offset ?? 0, limit ?? 50, context.RequestAborted);
                return page is null ? Results.Json(new ApiError("staff_access_unavailable"), statusCode: 403)
                    : Results.Ok(page);
            }));

        staff.MapGet("/cases/{caseId:guid}", (HttpContext context, Guid caseId) => WithRuntimeAsync(context,
            async store => await store.StaffDetailAsync(StaffAccess.ActorReference(context.User), caseId,
                context.RequestAborted) is { } detail ? Results.Ok(detail) : ApiErrors.CaseUnavailable()));

        staff.MapPost("/cases/{caseId:guid}/actions", (HttpContext context, Guid caseId, StaffActionRequest request) =>
            WithRuntimeAsync(context, async store =>
            {
                var result = await store.ApplyStaffActionAsync(StaffAccess.ActorReference(context.User), caseId,
                    request, context.RequestAborted);
                return result.Status switch
                {
                    StaffActionStatus.Applied when result.Assignment is not null => Results.Ok(result.Assignment),
                    StaffActionStatus.Applied => Results.NoContent(),
                    StaffActionStatus.Invalid => Results.BadRequest(new ApiError("invalid_action")),
                    StaffActionStatus.Stale => Results.Conflict(new ApiError("case_revision_conflict")),
                    StaffActionStatus.RetryConflict => Results.Conflict(new ApiError("retry_conflict")),
                    _ => ApiErrors.CaseUnavailable()
                };
            }));

        staff.MapGet("/cases/{caseId:guid}/evidence/{evidenceId:guid}", (HttpContext context, Guid caseId, Guid evidenceId) =>
            WithRuntimeAsync(context, async store =>
            {
                var reference = new CaseEvidenceReference(caseId, evidenceId);
                if (context.RequestServices.GetService<IPrivateEvidenceStore>() is not { } objects)
                {
                    return ApiErrors.CaseUnavailable();
                }

                var audit = context.RequestServices.GetRequiredService<IRestrictedAudit>();
                var delivery = new EvidenceDelivery(store, objects, audit);
                var stream = await delivery.OpenAsync(context.User, reference, context.RequestAborted);
                if (stream is null)
                {
                    return ApiErrors.CaseUnavailable();
                }
                var deliver = false;
                try
                {
                    deliver = await store.CanReadAsync(context.User, reference, context.RequestAborted);
                    if (!deliver)
                    {
                        await audit.AppendAsync(new(StaffAccess.ActorReference(context.User), AuditAction.EvidenceRead,
                            DateTimeOffset.UtcNow, null, AuditResult.Denied), CancellationToken.None);
                        return ApiErrors.CaseUnavailable();
                    }
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    return Results.File(stream, "application/octet-stream", fileDownloadName: "evidence");
                }
                finally
                {
                    if (!deliver)
                    {
                        await stream.DisposeAsync();
                    }
                }
            }));

        staff.MapPost("/cases/{caseId:guid}/evidence", (HttpContext context, Guid caseId) => WithRuntimeAsync(context,
            store => store.GuardEvidenceUploadAsync(StaffAccess.ActorReference(context.User), caseId, context.Request,
                context.RequestServices.GetService<IStaffEvidenceUpload>(), context.RequestAborted)));
    }

    private static async Task<IResult> WithRuntimeAsync(HttpContext context, Func<PostgresCaseStore, Task<IResult>> run)
    {
        if (!context.RequestServices.GetRequiredService<StaffAccess>().Ready
            || context.RequestServices.GetService<PostgresCaseStore>() is not { } store)
        {
            return Results.Json(new ApiError("staff_unavailable"), statusCode: 503);
        }

        try
        {
            return await run(store);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or HttpRequestException)
        {
            return Results.Json(new ApiError("staff_unavailable"), statusCode: 503);
        }
    }
}
