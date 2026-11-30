using Npgsql;

namespace HRConnect.Grievance.Cases;

internal sealed record InvestigationNote(Guid Id, string Text, DateTimeOffset CreatedAt);
internal sealed record InvestigationTask(Guid Id, string Text, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
internal sealed record InvestigationDetail(IReadOnlyList<InvestigationNote> Notes, IReadOnlyList<InvestigationTask> Tasks);

internal abstract record InvestigationCommand;
internal sealed record AddNote(string Text) : InvestigationCommand;
internal sealed record AddTask(string Text) : InvestigationCommand;
internal sealed record SetTaskCompletion(Guid TaskId, bool Completed) : InvestigationCommand;

internal static class Investigation
{
    public static StaffPermission? Permission(string? action) => action is "addNote" or "addTask" or "setTaskCompletion"
        ? StaffPermission.WriteInvestigation : null;

    public static InvestigationCommand? Parse(StaffActionRequest request) => request switch
    {
        { Queue: not null } or { Priority: not null } or { Owner: not null }
            or { Complexity: not null } or { InternalResolution: not null } => null,
        { Action: "addNote", Text: { Length: <= 16000 } text, TaskId: null, Completed: null }
            when Valid(text) => new AddNote(text.Trim()),
        { Action: "addTask", Text: { Length: <= 1024 } text, TaskId: null, Completed: null }
            when Valid(text) => new AddTask(text.Trim()),
        { Action: "setTaskCompletion", Text: null, TaskId: { } taskId, Completed: { } completed }
            when taskId != Guid.Empty => new SetTaskCompletion(taskId, completed),
        _ => null
    };

    private static bool Valid(string text) => !string.IsNullOrWhiteSpace(text) && !text.Contains('\0');

    public static async Task<bool> ApplyAsync(NpgsqlTransaction transaction, Guid caseId, InvestigationCommand action,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(action switch
        {
            AddNote => "INSERT INTO case_data.investigation_note (case_id, item_id, content) VALUES (@case, @id, @text)",
            AddTask => "INSERT INTO case_data.investigation_task (case_id, item_id, content) VALUES (@case, @id, @text)",
            SetTaskCompletion => """
                UPDATE case_data.investigation_task
                SET completed_at = CASE WHEN @completed THEN COALESCE(completed_at, clock_timestamp()) ELSE NULL END
                WHERE case_id = @case AND item_id = @id
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        }, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case", caseId);
        command.Parameters.AddWithValue("id", action is SetTaskCompletion completion ? completion.TaskId : Guid.NewGuid());
        switch (action)
        {
            case AddNote note: command.Parameters.AddWithValue("text", note.Text); break;
            case AddTask task: command.Parameters.AddWithValue("text", task.Text); break;
            case SetTaskCompletion state: command.Parameters.AddWithValue("completed", state.Completed); break;
        }
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    public static async Task<InvestigationDetail> ReadAsync(NpgsqlTransaction transaction, Guid caseId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT item_id, content, created_at, NULL::timestamptz, false AS is_task
              FROM case_data.investigation_note WHERE case_id = @case
            UNION ALL
            SELECT item_id, content, created_at, completed_at, true AS is_task
              FROM case_data.investigation_task WHERE case_id = @case
            ORDER BY created_at, item_id
            """, transaction.Connection, transaction);
        command.Parameters.AddWithValue("case", caseId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var notes = new List<InvestigationNote>();
        var tasks = new List<InvestigationTask>();
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            var text = reader.GetString(1);
            var created = reader.GetFieldValue<DateTimeOffset>(2);
            if (reader.GetBoolean(4))
            {
                tasks.Add(new(id, text, created, reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3)));
            }
            else
            {
                notes.Add(new(id, text, created));
            }
        }
        return new(notes, tasks);
    }
}
