using System.Text.Json.Serialization;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Evidence;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HRConnect.Grievance.Cases;

internal sealed record StaffQueueItem(Guid CaseId, string Queue, Guid? Owner, string CategoryId, string? Priority,
    DateTimeOffset SubmittedAt, long Revision, StaffTiming? Timing);

internal sealed record StaffQueuePage(long Total, IReadOnlyList<StaffQueueItem> Items);

internal sealed record StaffDetail(Guid CaseId, string Queue, Guid? Owner, string? Priority, long Revision, bool Closed,
    bool Conflict, string CategoryId, string Mode, DateTimeOffset SubmittedAt, string? SuggestedRoute, string[] Flags,
    Dictionary<string, string> Answers, string? NamedReporter, StaffTiming? Timing, string? InternalResolution,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InvestigationDetail? Investigation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EvidenceMetadata>? Evidence = null);

internal sealed record StaffAssignment(Guid CaseId, string Queue, Guid? Owner, string? Priority, long Revision,
    bool Closed, StaffTiming? Timing);

internal static class StaffQueueApi
{
    public static void AddStaffQueues(this IServiceCollection services, IConfiguration configuration)
    {
        var intake = configuration.GetSection("Intake:Policy").Get<IntakePolicy>() ?? new();
        var policy = configuration.GetSection("Staff:Policy").Get<StaffPolicy>() ?? new();
        services.AddScoped(provider => new StaffAccess(provider.GetRequiredService<IOptions<PilotConfiguration>>().Value,
            intake, provider.GetRequiredService<IntakeRules>(), policy, provider.GetService<ICurrentStaffDirectory>()));
        services.AddScoped(provider => new DeadlinePolicy(provider.GetRequiredService<TimeProvider>(),
            provider.GetService<IApprovedWorkflowPolicies>()));
        if (!string.IsNullOrEmpty(configuration.GetConnectionString("Grievance")))
        {
            services.AddScoped<PostgresCaseStore>();
            services.AddEvidence();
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

        staff.MapStaffActions();
        staff.MapEvidence();
    }

    internal static async Task<IResult> WithRuntimeAsync(HttpContext context, Func<PostgresCaseStore, Task<IResult>> run)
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
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or HttpRequestException
            or WorkflowPolicyUnavailableException)
        {
            return Results.Json(new ApiError("staff_unavailable"), statusCode: 503);
        }
    }
}
