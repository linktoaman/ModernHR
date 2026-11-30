using System.Text.Json;
using HRConnect.Grievance.Cases;
using Microsoft.AspNetCore.Http;

internal static class CaseMessagesTests
{
    /// <summary>ab71633e3b9745a5a5742419a59990ca / TASK-001 / AC-001: role-specific message projections never expose retry or identity metadata.</summary>
    public static void LabelsRespectReportingModeAndPermission()
    {
        var message = new StoredMessage(Guid.NewGuid(), "<b>plain text</b>", DateTimeOffset.UtcNow, false);
        var anonymous = CaseMessages.StaffView(message, false, "Synthetic employee name");
        Require(anonymous.SenderLabel == "Reporter (anonymous)" && anonymous.Text == message.Text
            && CaseMessages.StaffView(message, true, null).SenderLabel == "Reporter"
            && CaseMessages.StaffView(message, true, "Synthetic name").SenderLabel == "Synthetic name"
            && CaseMessages.EmployeeView(message).SenderLabel == "You"
            && CaseMessages.EmployeeView(message with { Staff = true }).SenderLabel == "Case staff",
            "Message labels must come from the viewer and allowed reporting mode, not the payload.");
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(anonymous));
        Require(payload.RootElement.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(
                new[] { "MessageId", "SenderLabel", "SenderSide", "SentAt", "Text" }),
            "Message payloads must expose only the approved fields.");
    }

    /// <summary>ab71633e3b9745a5a5742419a59990ca / TASK-001 / AC-002: rejects invalid input, scopes retry keys, and returns only matching committed receipts.</summary>
    public static void RejectInvalidCommandsAndConflictingRetries()
    {
        var retry = Guid.NewGuid();
        var request = new StaffActionRequest("sendMessage", 12, retry, Text: "  synthetic reply  ");
        var parsed = StaffActionsApi.ParseMessage(request)
            ?? throw new InvalidOperationException("Valid message rejected.");
        Require(parsed.Text == "synthetic reply" && StaffActionsApi.ParseMessage(request with { Queue = "injected" }) is null
            && CaseMessages.Parse(" \t\n", retry) is null && CaseMessages.Parse(new string('a', 4001), retry) is null
            && CaseMessages.Parse("invalid\0text", retry) is null && CaseMessages.Parse("no token", Guid.Empty) is null,
            "Both commands must accept bounded nonblank text and a valid retry token only.");
        var caseId = Guid.NewGuid();
        var key = CaseMessages.RetryKey(caseId, retry, null);
        Require(key.SequenceEqual(CaseMessages.RetryKey(caseId, retry, null))
            && !key.SequenceEqual(CaseMessages.RetryKey(Guid.NewGuid(), retry, null))
            && !key.SequenceEqual(CaseMessages.RetryKey(caseId, retry, Guid.NewGuid())),
            "Retries must be isolated by case and sender.");
        var stored = new StoredMessage(Guid.NewGuid(), parsed.Text, DateTimeOffset.UtcNow, true);
        Require(CaseMessages.ToResponse((StaffActionStatus.Applied, stored), parsed, true) is IValueHttpResult success
            && success.Value is CaseMessage receipt && receipt.MessageId == stored.Id
            && CaseMessages.ToResponse((StaffActionStatus.Applied, stored), parsed with { Text = "different" }, true)
                is IStatusCodeHttpResult { StatusCode: 409 }
            && CaseMessages.ToResponse((StaffActionStatus.Closed, null), parsed, true) is IStatusCodeHttpResult { StatusCode: 409 }
            && CaseMessages.ToResponse((StaffActionStatus.Unavailable, null), parsed, true) is IStatusCodeHttpResult { StatusCode: 404 },
            "Committed retries must use the original receipt and closed must differ from unavailable.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
