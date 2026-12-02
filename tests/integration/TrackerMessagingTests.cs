using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HRConnect.Grievance.Cases;

internal static partial class StaffLifecycleTests
{
    private static readonly string[] MessageFields = ["messageId", "senderLabel", "senderSide", "sentAt", "text"];
    private static readonly string[] SummaryFields = ["caseId", "categoryId", "mode", "status", "submittedAt"];

    private static void Fields(JsonElement value, IEnumerable<string> expected) => Require(
        value.EnumerateObject().Select(property => property.Name).ToHashSet().SetEquals(expected),
        "Response fields must match the viewer's allowlist.");

    /// <summary>ab71633e3b9745a5a5742419a59990ca TASK-003 AC-005: verifies mode-aware staff labels and employee-safe message fields.</summary>
    private static void TrackerMessageProjections()
    {
        var reporter = new StoredMessage(Guid.NewGuid(), "Synthetic reporter message", DateTimeOffset.UtcNow, false);
        var projections = new[] { CaseMessages.StaffView(reporter, false, NamedLabel),
            CaseMessages.StaffView(reporter, true, NamedLabel), CaseMessages.EmployeeView(reporter),
            CaseMessages.EmployeeView(reporter with { Staff = true }) };
        Require(projections.Select(message => message.SenderLabel).SequenceEqual(
            ["Reporter (anonymous)", NamedLabel, "You", "Case staff"]), "Unexpected viewer-specific message labels.");
        foreach (var projection in projections)
        {
            Fields(JsonSerializer.SerializeToElement(projection, JsonSerializerOptions.Web), MessageFields);
        }
    }

    private sealed partial class Fixture
    {
        /// <summary>ab71633e3b9745a5a5742419a59990ca TASK-003 AC-005: verifies both modes across HTTP, PostgreSQL, and restricted staff audit.</summary>
        public async Task TrackerMessagingAsync()
        {
            foreach (var mode in new[] { "named", "anonymous" })
            {
                var id = await SubmitAsync(mode, "no");
                var path = $"employee/cases/{id}";
                var unknown = $"employee/cases/{Guid.NewGuid()}";
                Require((await SendAsync("signed-out", path)).Status == HttpStatusCode.Unauthorized,
                    "A signed-out employee must not have access.");
                var list = await GetAsync("reporter", "employee/cases");
                var summary = list.EnumerateArray().Single(item => item.GetProperty("caseId").GetGuid() == id);
                Fields(summary, SummaryFields);
                Require(summary.GetProperty("mode").GetString() == mode
                    && (await GetAsync("employee", "employee/cases")).GetArrayLength() == 0,
                    "The tracker must list the case only for its returning owner.");
                await SameAsync("employee", path, unknown, HttpStatusCode.NotFound);

                var reporter = new EmployeeMessageRequest("Synthetic tracker follow-up", Guid.NewGuid());
                var denied = await SendAsync("employee", path + "/messages", JsonContent.Create(reporter));
                Require(denied.Status == HttpStatusCode.NotFound && denied == await SendAsync("employee",
                    unknown + "/messages", JsonContent.Create(reporter)), "Foreign and missing sends must be indistinguishable.");
                Require((await SendAsync("reporter", path + "/messages", JsonContent.Create(reporter with { Text = " " })))
                    .Status == HttpStatusCode.BadRequest, "A rejected send must not consume its retry token.");
                AssertHistory(await GetAsync("reporter", path), []);
                var employeeReceipt = await SendAsync("reporter", path + "/messages", JsonContent.Create(reporter));
                var employeeMessage = Json(employeeReceipt, HttpStatusCode.OK, "owner follow-up");
                Fields(employeeMessage, MessageFields);
                Require(employeeReceipt == await SendAsync("reporter", path + "/messages", JsonContent.Create(reporter))
                    && (await SendAsync("reporter", path + "/messages", JsonContent.Create(reporter with { Text = "Changed text" })))
                        .Status == HttpStatusCode.Conflict, "Only an unchanged retry may replay a receipt.");

                await ActAsync("hr", id, "acknowledge");
                var acknowledged = await GetAsync("reporter", path);
                Require(acknowledged.GetProperty("milestones").GetProperty("acknowledgedAt").GetDateTimeOffset() == Clock.Now,
                    "The employee tracker must reflect the committed acknowledgment.");

                var actions = CasePath(id) + "/actions";
                var reply = new StaffActionRequest("sendMessage", Revision(await DetailAsync("hr", id)),
                    Guid.NewGuid(), Text: "Synthetic tracker reply");
                var staffReceipt = await SendAsync("hr", actions, JsonContent.Create(reply));
                var staffMessage = Json(staffReceipt, HttpStatusCode.OK, "staff follow-up");
                Fields(staffMessage, MessageFields);
                Require(staffReceipt == await SendAsync("hr", actions, JsonContent.Create(reply)),
                    "Staff must also receive the original receipt on replay.");
                var expected = new List<Guid> { employeeMessage.GetProperty("messageId").GetGuid(),
                    staffMessage.GetProperty("messageId").GetGuid() };
                var staff = await DetailAsync("hr", id);
                var staffReporterMessage = staff.GetProperty("messages")[0];
                Fields(staffReporterMessage, MessageFields);
                Require(staffReporterMessage.GetProperty("senderLabel").GetString() ==
                    (mode == "anonymous" ? "Reporter (anonymous)" : NamedLabel), "Staff label must respect reporting mode.");
                Require(staff.GetProperty("namedReporter").GetString() == (mode == "anonymous" ? null : NamedLabel),
                    "Identity-permitted staff may receive a name only for named reports.");
                var employee = await GetAsync("reporter", path);
                AssertHistory(employee, expected);
                Require(employee.GetProperty("messages")[0].GetProperty("senderLabel").GetString() == "You"
                    && employee.GetProperty("messages")[1].GetProperty("senderLabel").GetString() == "Case staff"
                    && employee.GetProperty("messages")[1].GetProperty("text").GetString() == reply.Text,
                    "The owner must see both directions with safe labels and the committed reply text.");

                const string note = "Synthetic private tracker note";
                const string resolution = "Synthetic private tracker resolution";
                await ActAsync("hr", id, "addNote", command => command with { Text = note });
                var evidence = await UploadAsync("hr", id, HttpStatusCode.OK);
                Require((await SendAsync("reporter", CasePath(id))).Status == HttpStatusCode.Forbidden
                    && (await SendAsync("reporter", $"{CasePath(id)}/evidence/{evidence}")).Status == HttpStatusCode.Forbidden,
                    "Employees cannot open staff detail or evidence links.");

                await RaceTransferAsync(id, reply, expected);
                AssertHistory(await GetAsync("reporter", path), expected);
                await RaceClosureAsync(id, reporter, resolution, expected);
                var closedStaff = await DetailAsync("independent", id);
                var closed = await GetAsync("reporter", path);
                AssertHistory(closed, expected);
                Fields(closed, SummaryFields.Concat(["milestones", "messages", "canCompose", "closureGuidance"]));
                Fields(closed.GetProperty("milestones"), ["submittedAt", "acknowledgedAt", "closedAt"]);
                Require(closed.GetProperty("status").GetString() == "Fixture closed"
                    && !closed.GetProperty("canCompose").GetBoolean()
                    && closed.GetProperty("milestones").GetProperty("closedAt").ValueKind == JsonValueKind.String
                    && closed.GetProperty("closureGuidance").GetString() == "Synthetic closure guidance"
                    && closedStaff.GetProperty("internalResolution").GetString() == resolution,
                    "Closure must retain history, expose approved guidance, and keep the resolution staff-only.");
                var closedSummary = (await GetAsync("reporter", "employee/cases")).EnumerateArray()
                    .Single(item => item.GetProperty("caseId").GetGuid() == id);
                Fields(closedSummary, SummaryFields);
                Require(closedSummary.GetProperty("status").GetString() == closed.GetProperty("status").GetString(),
                    "List and detail must show the same committed status.");
                foreach (var artifact in new[] { resolution, note, evidence.ToString(), NamedLabel })
                {
                    Require(!closed.GetRawText().Contains(artifact, StringComparison.OrdinalIgnoreCase),
                        "No staff-only artifact may appear in the employee response.");
                }
                var closedReply = reply with { ExpectedRevision = Revision(closedStaff), RetryToken = Guid.NewGuid() };
                var closedStaffResponse = await SendAsync("independent", actions, JsonContent.Create(closedReply));
                var closedOwnerResponse = await SendAsync("reporter", path + "/messages",
                    JsonContent.Create(reporter with { RetryToken = Guid.NewGuid() }));
                foreach (var response in new[] { closedStaffResponse, closedOwnerResponse })
                {
                    Require(Json(response, HttpStatusCode.Conflict, "closed send").GetProperty("code").GetString() == "case_closed",
                        "Closure must fence new writes on both sides.");
                }
                if (mode == "anonymous")
                {
                    await AssertAnonymousArtifactsAsync(id, expected.Count, staff.GetRawText(), staffReceipt.Body, closedStaff.GetRawText());
                }
            }
        }

        private async Task RaceTransferAsync(Guid id, StaffActionRequest reply, List<Guid> expected)
        {
            var path = CasePath(id) + "/actions";
            var revision = Revision(await DetailAsync("hr", id));
            var transfer = new StaffActionRequest("reportConflict", revision, Guid.NewGuid());
            var competing = reply with { ExpectedRevision = revision, RetryToken = Guid.NewGuid(), Text = "Synthetic transfer-race reply" };
            var outcomes = await Task.WhenAll(SendAsync("hr", path, JsonContent.Create(transfer)),
                SendAsync("hr", path, JsonContent.Create(competing)));
            if (outcomes[0].Status == HttpStatusCode.OK)
            {
                Require(outcomes[1].Status == HttpStatusCode.NotFound, "A send losing to transfer must not commit.");
            }
            else
            {
                Require(Json(outcomes[0], HttpStatusCode.Conflict, "stale transfer").GetProperty("code").GetString()
                    == "case_revision_conflict", "A send that wins must invalidate the transfer revision.");
                expected.Add(Json(outcomes[1], HttpStatusCode.OK, "send before transfer").GetProperty("messageId").GetGuid());
                await ActAsync("hr", id, "reportConflict");
            }
            Require((await SendAsync("hr", path, JsonContent.Create(reply))).Status == HttpStatusCode.NotFound,
                "Former staff cannot replay a successful send after transfer.");
        }

        private async Task RaceClosureAsync(Guid id, EmployeeMessageRequest reporter, string resolution, List<Guid> expected)
        {
            var close = new StaffActionRequest("close", Revision(await DetailAsync("independent", id)),
                Guid.NewGuid(), InternalResolution: resolution);
            var late = reporter with { Text = "Synthetic close-race message", RetryToken = Guid.NewGuid() };
            var outcomes = await Task.WhenAll(SendAsync("independent", CasePath(id) + "/actions", JsonContent.Create(close)),
                SendAsync("reporter", $"employee/cases/{id}/messages", JsonContent.Create(late)));
            if (outcomes[1].Status == HttpStatusCode.OK)
            {
                Require(Json(outcomes[0], HttpStatusCode.Conflict, "stale closure").GetProperty("code").GetString()
                    == "case_revision_conflict", "A send that wins must invalidate the close revision.");
                expected.Add(Json(outcomes[1], HttpStatusCode.OK, "send before close").GetProperty("messageId").GetGuid());
                await ActAsync("independent", id, "close", command => command with { InternalResolution = resolution });
            }
            else
            {
                Require(outcomes[0].Status == HttpStatusCode.NoContent
                    && Json(outcomes[1], HttpStatusCode.Conflict, "send after closure").GetProperty("code").GetString()
                        == "case_closed", "A send losing to closure must not commit.");
            }
        }

        private static void AssertHistory(JsonElement detail, IEnumerable<Guid> expected)
        {
            var messages = detail.GetProperty("messages").EnumerateArray().ToArray();
            Require(messages.Select(message => message.GetProperty("messageId").GetGuid()).SequenceEqual(expected),
                "History must contain only committed, deduplicated messages in commit order.");
            foreach (var message in messages) Fields(message, MessageFields);
        }

        private async Task AssertAnonymousArtifactsAsync(Guid id, int count, params string[] staffResponses)
        {
            await using var artifact = administration.CreateCommand("""
                SELECT (SELECT jsonb_agg(to_jsonb(message)) FROM case_data.case_message AS message WHERE case_id = @id),
                    (SELECT jsonb_agg(to_jsonb(event)) FROM case_audit.staff_event AS event WHERE resource_reference = @id)
                """);
            artifact.Parameters.AddWithValue("id", id);
            await using var reader = await artifact.ExecuteReaderAsync();
            Require(await reader.ReadAsync() && !reader.IsDBNull(0) && !reader.IsDBNull(1),
                "Expected real message rows and restricted audit events.");
            using var messages = JsonDocument.Parse(reader.GetString(0));
            Require(messages.RootElement.GetArrayLength() == count, "Only committed messages may be stored.");
            foreach (var row in messages.RootElement.EnumerateArray())
            {
                Fields(row, ["case_id", "message_id", "case_revision", "retry_key", "content", "sent_at", "staff_sender"]);
            }
            var audit = reader.GetString(1);
            using var events = JsonDocument.Parse(audit);
            Require(events.RootElement.EnumerateArray().Any(entry => entry.GetProperty("action").GetString() == "message_write"),
                "Expected a restricted message write event for the anonymous case.");
            foreach (var response in staffResponses.Concat([reader.GetString(0), audit]))
            {
                foreach (var canary in new[] { NamedLabel, Adapters.Reference("reporter").ToString(), Adapters.ReporterReference(id).ToString() })
                {
                    Require(!response.Contains(canary, StringComparison.OrdinalIgnoreCase),
                        "Anonymous message responses, persisted messages and audit cannot include identity or ownership join keys.");
                }
            }
        }
    }
}
