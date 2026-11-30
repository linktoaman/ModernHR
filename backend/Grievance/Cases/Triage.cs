using System.Text.Json.Serialization;

namespace HRConnect.Grievance.Cases;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StaffActionRequest(string? Action, long? ExpectedRevision, Guid? RetryToken,
    string? Queue = null, string? Priority = null, Guid? Owner = null);

internal enum StaffActionStatus { Unavailable, Invalid, Stale, RetryConflict, Applied }

internal sealed record StaffActionResult(StaffActionStatus Status, StaffAssignment? Assignment = null);

internal static class Triage
{
    public static StaffPermission? Permission(string? action) => action switch
    {
        "confirmTriage" or "changeTriage" => StaffPermission.Triage,
        "assign" => StaffPermission.Assign,
        "reportConflict" => StaffPermission.ReportConflict,
        _ => null
    };

    public static StaffCaseScope? Plan(StaffAccess access, StaffActor actor, StaffCaseScope current,
        StaffActionRequest request, string? suggestedRoute, StaffActor? owner)
    {
        if (current.Closed || request.Owner == Guid.Empty || Permission(request.Action) is not { } permission
            || !access.Allows(actor, current, permission | StaffPermission.Read))
        {
            return null;
        }

        var next = current with { Revision = current.Revision + 1 };
        switch (request.Action)
        {
            case "confirmTriage":
            case "changeTriage":
                var queue = request.Action == "confirmTriage"
                    ? (current.Conflict ? current.Queue.Queue : suggestedRoute ?? current.Queue.Queue) : request.Queue;
                if ((request.Action == "confirmTriage" && request.Queue is not null) || request.Owner is not null
                    || access.FindQueue(queue) is not { } destination || !access.HasPriority(request.Priority)
                    || (current.Conflict != (destination == access.Independent))
                    || (destination != current.Queue && !actor.HasQueue(destination.Grant)))
                {
                    return null;
                }
                return destination == current.Queue
                    ? next with { Priority = request.Priority }
                    : next with { Queue = destination, Priority = request.Priority, Owner = null, ExplicitStaff = [] };

            case "assign":
                if (request.Queue is not null || request.Priority is not null)
                {
                    return null;
                }
                break;

            case "reportConflict":
                if (current.Conflict || current.Queue == access.Independent || request.Queue is not null
                    || request.Priority is not null)
                {
                    return null;
                }
                next = next with
                {
                    Conflict = true, Queue = access.Independent, FormerGrant = current.Queue.Grant,
                    FormerStaff = current.Owner is { } formerOwner
                        ? [.. current.ExplicitStaff, formerOwner, actor.Reference]
                        : [.. current.ExplicitStaff, actor.Reference],
                    ExplicitStaff = [], Owner = null
                };
                break;
        }

        return request.Owner is null || (owner?.Reference == request.Owner && access.CanOwn(owner, next))
            ? next with { Owner = request.Owner } : null;
    }
}
