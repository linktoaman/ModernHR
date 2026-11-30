using System.Text.Json.Serialization;
using HRConnect.Grievance.Security;

namespace HRConnect.Grievance.Cases;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StaffActionRequest(string? Action, long? ExpectedRevision, Guid? RetryToken,
    string? Queue = null, string? Priority = null, Guid? Owner = null, string? Complexity = null,
    string? InternalResolution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? TaskId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Completed = null);

internal abstract record WorkflowCommand;
internal sealed record AcknowledgeCase : WorkflowCommand;
internal sealed record ClassifyCase(string Complexity) : WorkflowCommand;
internal sealed record CloseCase(string InternalResolution) : WorkflowCommand;

internal static class StaffActionsApi
{
    public static StaffPermission? Permission(string? action) => action switch
    {
        "acknowledge" => StaffPermission.Acknowledge,
        "classify" => StaffPermission.Classify,
        "close" => StaffPermission.Close,
        _ => Triage.Permission(action) ?? Investigation.Permission(action)
    };

    public static WorkflowCommand? ParseWorkflow(StaffActionRequest request) => request switch
    {
        { Queue: not null } or { Priority: not null } or { Owner: not null }
            or { Text: not null } or { TaskId: not null } or { Completed: not null } => null,
        { Action: "acknowledge", Complexity: null, InternalResolution: null } => new AcknowledgeCase(),
        { Action: "classify", Complexity: { Length: > 0 and <= 128 } complexity, InternalResolution: null }
            when !string.IsNullOrWhiteSpace(complexity) && !complexity.Contains('\0') => new ClassifyCase(complexity),
        { Action: "close", Complexity: null, InternalResolution: { Length: > 0 and <= 16000 } resolution }
            when !string.IsNullOrWhiteSpace(resolution) && !resolution.Contains('\0') => new CloseCase(resolution.Trim()),
        _ => null
    };

    public static MessageCommand? ParseMessage(StaffActionRequest request) => request switch
    {
        { Action: "sendMessage", ExpectedRevision: >= 0, Queue: null, Priority: null, Owner: null,
            Complexity: null, InternalResolution: null, TaskId: null, Completed: null } =>
            CaseMessages.Parse(request.Text, request.RetryToken),
        _ => null
    };

    public static void MapStaffActions(this RouteGroupBuilder staff) =>
        staff.MapPost("/cases/{caseId:guid}/actions", (HttpContext context, Guid caseId, StaffActionRequest request) =>
            StaffQueueApi.WithRuntimeAsync(context, async store =>
            {
                var actor = StaffAccess.ActorReference(context.User);
                if (request.Action == "sendMessage")
                {
                    var message = ParseMessage(request);
                    return await store.SendStaffMessageAsync(caseId, message, actor,
                        message is null ? null : request.ExpectedRevision, context.RequestAborted);
                }

                var result = await store.ApplyStaffActionAsync(actor, caseId, request, context.RequestAborted);
                return result.Status switch
                {
                    StaffActionStatus.Applied when result.Transferred => Results.Ok(new { transferred = true }),
                    StaffActionStatus.Applied when result.Assignment is not null => Results.Ok(result.Assignment),
                    StaffActionStatus.Applied => Results.NoContent(),
                    StaffActionStatus.Invalid => Results.BadRequest(new ApiError("invalid_action")),
                    StaffActionStatus.Stale => Results.Conflict(new ApiError("case_revision_conflict")),
                    StaffActionStatus.RetryConflict => Results.Conflict(new ApiError("retry_conflict")),
                    _ => ApiErrors.CaseUnavailable()
                };
            }));
}
