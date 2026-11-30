using System.Text.Json;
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

internal sealed record StaffQueuePage(long Total, IReadOnlyList<StaffQueueItem> Items, string QueueKind, string? NextCursor);

internal sealed record StaffQueueCursor(Guid CaseId, DateTimeOffset SubmittedAt, string? Priority)
{
    [JsonIgnore]
    public int Rank => Priority is null ? 2 : Priority.Equals("urgent", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    [JsonIgnore]
    public string SortPriority => Priority?.ToLowerInvariant() ?? "";

    public static string Encode(StaffQueueItem item) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
        new StaffQueueCursor(item.CaseId, item.SubmittedAt, item.Priority)));

    public static StaffQueueCursor? Decode(string value)
    {
        if (value.Length > 1024) return null;
        try
        {
            var cursor = JsonSerializer.Deserialize<StaffQueueCursor>(Convert.FromBase64String(value));
            return cursor is { CaseId: var id, SubmittedAt: var submittedAt }
                && id != Guid.Empty && submittedAt != default
                && (cursor.Priority is null || StaffPolicy.ValidIdentifier(cursor.Priority)) ? cursor : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }
}

internal sealed record StaffOption(string Id, string Label);
internal sealed record StaffOptions(StaffOption[] Queues, StaffOption[] Priorities,
    Dictionary<string, StaffOption[]> OwnersByQueue, StaffOption[] Complexities);

internal sealed record StaffDetail(Guid CaseId, string Queue, Guid? Owner, string? Priority, long Revision, bool Closed,
    bool Conflict, string CategoryId, string Mode, DateTimeOffset SubmittedAt, string? SuggestedRoute, string[] Flags,
    Dictionary<string, string> Answers, string? NamedReporter, StaffTiming? Timing, string? InternalResolution,
    bool TriageConfirmed, string[] Capabilities, StaffOptions Options,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InvestigationDetail? Investigation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EvidenceMetadata>? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CaseMessage>? Messages = null);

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
        Func<HttpContext, Task<IResult>> session = context => WithRuntimeAsync(context, async _ =>
        {
            var access = context.RequestServices.GetRequiredService<StaffAccess>();
            var actor = await access.ResolveAsync(StaffAccess.ActorReference(context.User), context.RequestAborted);
            return actor?.Has(StaffPermission.Read) == true ? Results.Ok(new { queueKind = access.QueueKind(actor) })
                : Results.Json(new ApiError("staff_access_unavailable"), statusCode: 403);
        });
        staff.MapGet("/session", session);

        staff.MapGet("/queues", (HttpContext context, string? status, string? search, string? cursor, int? limit) =>
            WithRuntimeAsync(context, async store =>
            {
                var after = cursor is null ? null : StaffQueueCursor.Decode(cursor);
                if (status is not (null or "open" or "closed") || search?.Length > 128
                    || (cursor is not null && after is null) || limit is < 1 or > 100)
                {
                    return Results.BadRequest(new ApiError("invalid_queue_query"));
                }
                var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
                var page = await store.StaffQueueAsync(StaffAccess.ActorReference(context.User), status == "closed",
                    term, after, limit ?? 50, context.RequestAborted);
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
