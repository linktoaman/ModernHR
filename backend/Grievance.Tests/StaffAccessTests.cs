using System.Text.Json;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Security;

internal static class StaffAccessTests
{
    private static readonly QueueAccess TriageQueue = new("triage-test", "triage-access-test");
    private static readonly QueueAccess IndependentQueue = new("independent-test", "independent-access-test");
    private const string Priority = "reviewed-priority-test";

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-001 / AC-001: fallback, assignment and reassignment require current scope and action permission.</summary>
    public static void UnassignedFallbackAndAssignmentRequireCurrentScope()
    {
        var access = Access();
        var dispatcher = Actor(StaffPermission.Read | StaffPermission.Assign | StaffPermission.Triage, TriageQueue.Grant);
        var reader = Actor(StaffPermission.Read, TriageQueue.Grant);
        var replacement = Actor(StaffPermission.Read, TriageQueue.Grant);
        var outsider = Actor(StaffPermission.Read | StaffPermission.Assign, IndependentQueue.Grant);
        var inactive = reader with { Membership = reader.Membership with { ActiveCaseStaff = false } };
        var fallback = InitialScope();
        var assign = new StaffActionRequest("assign", fallback.Revision, Guid.NewGuid(), Owner: reader.Reference);

        Assert(fallback.Owner is null && access.Allows(reader, fallback, StaffPermission.Read),
            "An unassigned case must remain in the accountable queue.");
        Assert(!access.Allows(outsider, fallback, StaffPermission.Read) && !access.Allows(inactive, fallback, StaffPermission.Read),
            "Other queues and inactive staff must not see the fallback case.");
        Assert(Triage.Plan(access, reader, fallback, assign, null, reader) is null
            && Triage.Plan(access, dispatcher, fallback, assign, null, inactive) is null
            && Triage.Plan(access, dispatcher, fallback, assign with { Owner = outsider.Reference }, null, outsider) is null,
            "Assignment requires action permission and an active, in-queue owner.");

        var assigned = Triage.Plan(access, dispatcher, fallback, assign, null, reader)!;
        var reassigned = Triage.Plan(access, dispatcher, assigned,
            assign with { ExpectedRevision = assigned.Revision, Owner = replacement.Reference }, null, replacement)!;
        var confirmed = Triage.Plan(access, dispatcher, reassigned,
            new("confirmTriage", reassigned.Revision, Guid.NewGuid(), Priority: Priority), null, null)!;
        Assert(assigned.Owner == reader.Reference && reassigned.Owner == replacement.Reference
            && confirmed.Queue == TriageQueue && confirmed.Priority == Priority,
            "Assignment, reassignment and fallback confirmation preserve the approved accountable route.");
        Assert(access.Allows(reader, confirmed, StaffPermission.Read) && !access.Allows(outsider, confirmed, StaffPermission.Read),
            "Owner changes must not turn a case into a cross-queue disclosure.");
    }

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-001 / AC-002: the transferred scope revokes former team and explicit grants across read, search, action and evidence permissions.</summary>
    public static void ConflictTransferRevokesFormerScope()
    {
        var access = Access();
        var grants = StaffPermission.Read | StaffPermission.Search | StaffPermission.Triage | StaffPermission.Assign
            | StaffPermission.ReportConflict | StaffPermission.ReadEvidence | StaffPermission.WriteEvidence
            | StaffPermission.ReadMessages | StaffPermission.WriteMessages
            | StaffPermission.ReadInvestigation | StaffPermission.WriteInvestigation;
        var former = Actor(grants, TriageQueue.Grant);
        var dualMember = Actor(grants, TriageQueue.Grant, IndependentQueue.Grant);
        var explicitMember = Actor(grants, IndependentQueue.Grant);
        var independent = Actor(grants, IndependentQueue.Grant);
        var current = InitialScope() with { Owner = former.Reference, ExplicitStaff = [explicitMember.Reference] };
        var transfer = new StaffActionRequest("reportConflict", current.Revision, Guid.NewGuid());
        var atIntake = InitialScope() with { Conflict = true, Queue = IndependentQueue };
        Assert(access.Allows(independent, atIntake, StaffPermission.Read)
            && !access.Allows(dualMember, atIntake, StaffPermission.Read),
            "A known intake conflict must never be disclosed through ordinary-team access.");
        var operations = new[] { StaffPermission.Read, StaffPermission.Search, StaffPermission.Assign,
            StaffPermission.ReadEvidence, StaffPermission.WriteEvidence, StaffPermission.ReadMessages,
            StaffPermission.WriteMessages, StaffPermission.ReadInvestigation, StaffPermission.WriteInvestigation };

        Assert(operations.All(operation => access.Allows(explicitMember, current, operation)),
            "The explicit member could reach the original case even without a queue grant.");
        Assert(Triage.Plan(access, former, current, transfer with { Owner = dualMember.Reference }, null, dualMember) is null,
            "A conflicted assignee cannot keep access by also belonging to the independent queue.");
        var transferred = Triage.Plan(access, former, current, transfer, null, null)!;
        Assert(transferred.Conflict && transferred.Queue == IndependentQueue && transferred.Owner is null
            && transferred.ExplicitStaff.Length == 0 && transferred.Revision == current.Revision + 1,
            "One transition replaces queue scope, clears ownership and explicit grants, and advances the revision.");
        Assert(operations.All(operation => access.Allows(independent, transferred, operation)
            && !access.Allows(former, transferred, operation) && !access.Allows(dualMember, transferred, operation)
            && !access.Allows(explicitMember, transferred, operation)),
            "Subsequent permissions must consult the transferred scope, including when an explicit member has an independent grant.");
        var replacement = Triage.Plan(access, former, current,
            transfer with { Owner = independent.Reference }, null, independent);
        Assert(replacement is not null && replacement.Owner == independent.Reference
            && !access.Allows(former, replacement, StaffPermission.Read),
            "A valid independent owner can be assigned during transfer without returning former-team case access.");
        Assert(Triage.Plan(access, independent, transferred,
            new("changeTriage", transferred.Revision, Guid.NewGuid(), TriageQueue.Queue, Priority), null, null) is null,
            "A known conflict cannot be routed back to the ordinary team.");
    }

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc / TASK-004 / AC-007: The case detail wire projection exposes only approved routing and read-only closed capabilities.</summary>
    public static async Task CaseDetailUsesScopedControlsAsync()
    {
        var access = Access();
        var actor = Actor(StaffPermission.Read | StaffPermission.Triage | StaffPermission.ReadResolution,
            TriageQueue.Grant, IndependentQueue.Grant);
        var scope = InitialScope();
        var open = await access.CaseControlsAsync(actor, scope, null, null, null, CancellationToken.None);
        var detail = new StaffDetail(Guid.NewGuid(), scope.Queue.Queue, null, Priority, 2, false, false,
            "category-test", "named", DateTimeOffset.UnixEpoch, null, [], [], null, null, null, true,
            open.Capabilities, open.Options);
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var payload = JsonSerializer.SerializeToElement(detail, jsonOptions);
        var options = payload.GetProperty("options");
        Assert(payload.GetProperty("triageConfirmed").GetBoolean()
            && payload.GetProperty("capabilities").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(["readResolution", "confirmTriage", "changeTriage"])
            && options.GetProperty("queues")[0].GetProperty("id").GetString() == TriageQueue.Queue
            && options.GetProperty("queues").GetArrayLength() == 1
            && options.GetProperty("priorities")[0].GetProperty("id").GetString() == Priority,
            "Only approved options within current case access may reach the browser.");
        var closed = await access.CaseControlsAsync(actor, scope with { Closed = true }, null, null, null,
            CancellationToken.None);
        Assert(closed.Capabilities.SequenceEqual(["readResolution"]) && closed.Options.Queues.Length == 0,
            "A closed case must not expose write controls or options.");
    }

    private static StaffAccess Access()
    {
        var pilot = new PilotConfiguration();
        var intake = new IntakePolicy { Independent = IndependentQueue, Fallback = TriageQueue };
        return new(pilot, intake, new(intake), new StaffPolicy
        {
            Queues = [TriageQueue, IndependentQueue], Priorities = [Priority]
        });
    }

    private static StaffCaseScope InitialScope() => new(TriageQueue, null, false, null, [], [], null, 0, false);

    private static StaffActor Actor(StaffPermission permissions, params string[] grants) =>
        new(Guid.NewGuid(), new(true, permissions, grants));

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
