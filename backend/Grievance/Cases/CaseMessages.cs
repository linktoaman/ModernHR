using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using HRConnect.Grievance.Security;
using Npgsql;

namespace HRConnect.Grievance.Cases;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmployeeMessageRequest(string? Text, Guid? RetryToken);

public sealed record CaseMessage(Guid MessageId, string Text, DateTimeOffset SentAt, string SenderSide, string SenderLabel);

internal sealed record MessageCommand(string Text, Guid RetryToken);

internal sealed record StoredMessage(Guid Id, string Text, DateTimeOffset SentAt, bool Staff);

internal static class CaseMessages
{
    public static MessageCommand? Parse(string? text, Guid? retryToken) =>
        text is { Length: > 0 and <= 4000 } && !string.IsNullOrWhiteSpace(text) && !text.Contains('\0')
        && retryToken is { } retry && retry != Guid.Empty ? new(text.Trim(), retry) : null;

    public static CaseMessage EmployeeView(StoredMessage message) => Project(message, message.Staff ? "Case staff" : "You");

    public static CaseMessage StaffView(StoredMessage message, bool named, string? permittedNamedLabel) =>
        Project(message, message.Staff ? "Case staff" : !named ? "Reporter (anonymous)" : permittedNamedLabel ?? "Reporter");

    private static CaseMessage Project(StoredMessage message, string label) =>
        new(message.Id, message.Text, message.SentAt, message.Staff ? "staff" : "reporter", label);

    public static async Task<IReadOnlyList<CaseMessage>> ReadAsync(NpgsqlTransaction transaction, Guid caseId,
        Func<StoredMessage, CaseMessage> project, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT message_id, content, sent_at, staff_sender
            FROM case_data.case_message WHERE case_id = @case_id ORDER BY case_revision
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case_id", caseId);
        await using var reader = await command.ExecuteReaderAsync(token);
        List<CaseMessage> messages = [];
        while (await reader.ReadAsync(token))
        {
            messages.Add(project(Read(reader)));
        }
        return messages;
    }

    public static byte[] RetryKey(Guid caseId, Guid retry, Guid? staffActor) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{caseId:D}/{(staffActor is { } actor ? actor.ToString("D") : "reporter")}/{retry:D}"));

    public static async Task<StoredMessage?> ReplayAsync(NpgsqlTransaction transaction, Guid caseId,
        byte[] retryKey, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT message_id, content, sent_at, staff_sender
            FROM case_data.case_message WHERE case_id = @case_id AND retry_key = @retry_key
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("retry_key", retryKey);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    public static async Task<StoredMessage?> StageAsync(NpgsqlTransaction transaction, Guid caseId, byte[] retryKey,
        MessageCommand message, bool staff, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO case_data.case_message (case_id, message_id, case_revision, retry_key, content, staff_sender)
            SELECT case_id, @message_id, staff_revision + 1, @retry_key, @content, @staff_sender
            FROM case_data.case_record WHERE case_id = @case_id
            RETURNING message_id, content, sent_at, staff_sender
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case_id", caseId);
        command.Parameters.AddWithValue("message_id", Guid.NewGuid());
        command.Parameters.AddWithValue("retry_key", retryKey);
        command.Parameters.AddWithValue("content", message.Text);
        command.Parameters.AddWithValue("staff_sender", staff);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Read(reader) : null;
    }

    public static IResult ToResponse((StaffActionStatus Status, StoredMessage? Receipt) result,
        MessageCommand? message, bool staff) => result switch
    {
        (StaffActionStatus.Applied, { } receipt) when !Matches(receipt, message) => Conflict("retry_conflict"),
        (StaffActionStatus.Applied, { } receipt) => Results.Ok(staff ? StaffView(receipt, false, null) : EmployeeView(receipt)),
        (StaffActionStatus.Closed, _) => Conflict("case_closed"),
        (StaffActionStatus.Stale, _) when staff => Conflict("case_revision_conflict"),
        (StaffActionStatus.Invalid, _) => Results.BadRequest(new ApiError(staff ? "invalid_action" : "invalid_message")),
        _ => ApiErrors.CaseUnavailable()
    };

    private static bool Matches(StoredMessage receipt, MessageCommand? message) => receipt.Text == message?.Text;

    private static IResult Conflict(string code) => TypedResults.Conflict(new ApiError(code));

    private static StoredMessage Read(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3));
}

internal sealed partial class PostgresCaseStore
{
    internal Task<IResult> SendEmployeeMessageAsync(Guid caseId, MessageCommand? message,
        Func<CancellationToken, Task<bool>> ownsCase, CancellationToken token) =>
        SendMessageAsync(caseId, message, null, null, ownsCase, token);

    internal Task<IResult> SendStaffMessageAsync(Guid caseId, MessageCommand? message, Guid? staffActor,
        long? expectedRevision, CancellationToken token) =>
        SendMessageAsync(caseId, message, staffActor, expectedRevision, null, token);

    private async Task<IResult> SendMessageAsync(Guid caseId, MessageCommand? message, Guid? staffActor,
        long? expectedRevision, Func<CancellationToken, Task<bool>>? ownsCase, CancellationToken token)
    {
        var staff = ownsCase is null;
        var key = message is null ? null : CaseMessages.RetryKey(caseId, message.RetryToken, staffActor);
        var result = staff
            ? await GuardStaffWriteAsync(staffActor, caseId, StaffPermission.WriteMessages, "message_write",
                expectedRevision, StageAsync, token, ReplayAsync)
            : await GuardEmployeeMessageWriteAsync(caseId, ownsCase!, StageAsync, token, ReplayAsync);
        return CaseMessages.ToResponse(result, message, staff);

        Task<StoredMessage?> StageAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken) =>
            key is null ? Task.FromResult<StoredMessage?>(null)
                : CaseMessages.StageAsync(transaction, caseId, key, message!, staff, cancellationToken);

        Task<StoredMessage?> ReplayAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken) =>
            key is null ? Task.FromResult<StoredMessage?>(null)
                : CaseMessages.ReplayAsync(transaction, caseId, key, cancellationToken);
    }
}
