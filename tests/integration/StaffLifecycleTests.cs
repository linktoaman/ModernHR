using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Evidence;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

internal static partial class StaffLifecycleTests
{
    private const string Version = "synthetic-lifecycle";
    private const string Category = "fixture-category";
    private const string NamedLabel = "Synthetic named reporter";
    private const string Priority = "fixture-priority";
    private const string Complexity = "fixture-complexity";
    private const string Queue = "staff/queues?status=open&limit=1";
    private static readonly QueueAccess Ordinary = new("fixture-hr", "fixture-hr-grant");
    private static readonly QueueAccess Independent = new("fixture-independent", "fixture-independent-grant");
    private static readonly StaffPermission All = Enum.GetValues<StaffPermission>().Aggregate((left, right) => left | right);

    /// <summary>c49df8d6163b4fd1b8aee92f4f9656bc TASK-005 AC-009: checks intake isolation, transfer revocation and the closed write fence.</summary>
    public static void ConflictAndClosurePolicy()
    {
        var fixture = new Adapters();
        var policy = Intake();
        var rules = new IntakeRules(policy);
        var access = Access(policy, rules, fixture);
        var hr = fixture.Actor("hr");
        var decision = rules.Evaluate(Submission("anonymous", "yes"), out _)
            ?? throw new InvalidOperationException("Synthetic conflict submission rejected.");
        var intake = new StaffCaseScope(decision.InitialAccess, null, decision.Conflict, null, [], [], null, 0, false);
        var before = intake with { Queue = Ordinary, Conflict = false, Owner = hr.Reference };
        var after = Triage.Plan(access, hr, before, new("reportConflict", 0, Guid.NewGuid()), null, null)
            ?? throw new InvalidOperationException("Synthetic transfer rejected.");
        foreach (var permission in new[] { StaffPermission.Read, StaffPermission.Search, StaffPermission.ReadEvidence,
            StaffPermission.ReadMessages, StaffPermission.WriteMessages, StaffPermission.Triage })
        {
            Require(access.Allows(hr, before, permission), $"HR must initially hold {permission}.");
            foreach (var scope in new[] { intake, after })
            {
                Require(access.Allows(fixture.Actor("independent"), scope, permission)
                    && !access.Allows(hr, scope, permission) && !access.Allows(fixture.Actor("conflicted"), scope, permission),
                    $"Conflicted staff isolation failed for {permission}.");
            }
        }
        Require(WorkflowEvents.CanWrite(false, after.Revision, null)
            && !WorkflowEvents.CanWrite(true, after.Revision + 1, null)
            && !WorkflowEvents.CanWrite(true, after.Revision + 1, after.Revision + 1),
            "Closed cases must reject both employee and staff sends.");
    }

    /// <summary>
    /// c49df8d6163b4fd1b8aee92f4f9656bc TASK-005 AC-009: checks the real HTTP/store lifecycle and concurrent operations.
    /// Set HRCONNECT_STAFF_TEST_DATABASE (runtime) and HRCONNECT_STAFF_TEST_ADMIN (fixture owner)
    /// to distinct roles on the same empty disposable Grievance database with migrations 001–006 applied.
    /// The suite leaves synthetic records for inspection; discard the fixture database after the run.
    /// </summary>
    public static async Task RunAsync()
    {
        TrackerMessageProjections();
        var runtime = Environment.GetEnvironmentVariable("HRCONNECT_STAFF_TEST_DATABASE");
        var admin = Environment.GetEnvironmentVariable("HRCONNECT_STAFF_TEST_ADMIN");
        if (string.IsNullOrWhiteSpace(runtime) && string.IsNullOrWhiteSpace(admin))
        {
            Console.WriteLine("Staff lifecycle integration skipped: configure the disposable PostgreSQL fixture.");
            return;
        }
        Require(!string.IsNullOrWhiteSpace(runtime) && !string.IsNullOrWhiteSpace(admin), "Both fixture connections are required.");
        var runtimeSettings = new NpgsqlConnectionStringBuilder(runtime!);
        var adminSettings = new NpgsqlConnectionStringBuilder(admin!);
        Require(runtimeSettings.Host == adminSettings.Host && runtimeSettings.Port == adminSettings.Port
            && runtimeSettings.Database == adminSettings.Database && runtimeSettings.Username != adminSettings.Username,
            "Use distinct roles on the same disposable database.");
        await using var fixture = new Fixture(runtime!, admin!);
        await fixture.StartAsync();
        var intake = await fixture.SubmitAsync("named", "yes");
        var anonymous = await fixture.SubmitAsync("anonymous", "yes");
        var ordinary = await fixture.SubmitAsync("named", "no");
        var unknown = Guid.NewGuid();
        var conflictEvidence = await fixture.UploadAsync("independent", intake, HttpStatusCode.OK);
        var page = await fixture.GetAsync("hr", Queue);
        Require(page.GetProperty("total").GetInt64() == 1 && page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null
            && page.GetProperty("items")[0].GetProperty("caseId").GetGuid() == ordinary,
            "Independent cases must not affect ordinary queue rows, counts, or cursors.");
        var first = await fixture.GetAsync("independent", Queue);
        var cursor = Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!);
        var second = await fixture.GetAsync("independent", $"{Queue}&cursor={cursor}");
        Require(first.GetProperty("total").GetInt64() == 2 && new[] { first, second }
            .Select(result => result.GetProperty("items")[0].GetProperty("caseId").GetGuid()).ToHashSet()
            .SetEquals([intake, anonymous]), "Independent staff can page both conflict cases.");
        foreach (var actor in new[] { "hr", "conflicted", "reporter", "employee", "oversight", "operator" })
        {
            await fixture.AssertDeniedAsync(actor, intake, unknown, conflictEvidence,
                actor is "hr" or "conflicted" ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden);
        }
        await fixture.SameAsync("employee", $"employee/cases/{intake}", $"employee/cases/{unknown}", HttpStatusCode.NotFound);
        Require(!(await fixture.GetAsync("reporter", $"employee/cases/{intake}")).GetRawText().Contains(NamedLabel),
            "The reporter receipt must not include identity content.");
        Require((await fixture.DetailAsync("independent", intake)).GetProperty("namedReporter").GetString() == NamedLabel
            && (await fixture.DetailAsync("limited", intake)).GetProperty("namedReporter").ValueKind == JsonValueKind.Null,
            "Named identity is visible only with explicit identity permission and current scope.");
        var anonymousDetail = await fixture.DetailAsync("independent", anonymous);
        Require(anonymousDetail.GetProperty("namedReporter").ValueKind == JsonValueKind.Null
            && !anonymousDetail.TryGetProperty("reporterReference", out _)
            && !anonymousDetail.GetRawText().Contains(fixture.Adapters.ReporterReference(anonymous).ToString(), StringComparison.OrdinalIgnoreCase)
            && !anonymousDetail.GetRawText().Contains(fixture.Adapters.Reference("reporter").ToString()),
            "Identity-permitted staff must not receive an anonymous identity or join key.");
        await fixture.AssertAnonymousThreadAsync(anonymous);

        var detail = await fixture.DetailAsync("hr", ordinary);
        Require(detail.GetProperty("owner").ValueKind == JsonValueKind.Null && detail.GetProperty("queue").GetString() == Ordinary.Queue,
            "An unassigned case must remain in its accountable queue.");
        await fixture.ActAsync("hr", ordinary, "confirmTriage", request => request with { Priority = Priority });
        foreach (var owner in new[] { "hr", "conflicted" })
        {
            await fixture.ActAsync("hr", ordinary, "assign", request => request with { Owner = fixture.Adapters.Reference(owner) });
        }
        detail = await fixture.DetailAsync("hr", ordinary);
        var timing = detail.GetProperty("timing");
        var due = timing.GetProperty("acknowledgmentDueAt").GetDateTimeOffset();
        Require(detail.GetProperty("triageConfirmed").GetBoolean() && detail.GetProperty("owner").GetGuid() == fixture.Adapters.Reference("conflicted")
            && due == fixture.Clock.Now.AddMinutes(10), "Confirmation, reassignment and the initial deadline must commit.");
        fixture.Clock.Now = due.AddSeconds(1);
        Require((await fixture.DetailAsync("hr", ordinary)).GetProperty("timing").GetProperty("acknowledgment").GetString() == "Overdue",
            "The controlled clock must move a pending deadline to overdue.");
        await fixture.ActAsync("hr", ordinary, "acknowledge");
        await fixture.ActAsync("hr", ordinary, "classify", request => request with { Complexity = Complexity });
        timing = (await fixture.DetailAsync("hr", ordinary)).GetProperty("timing");
        Require(timing.GetProperty("acknowledgment").GetString() == "Late"
            && timing.GetProperty("resolutionDueAt").GetDateTimeOffset() == fixture.Clock.Now.AddHours(2),
            "Late acknowledgment and reclassification must commit the approved timing facts.");

        await fixture.ActAsync("hr", ordinary, "addNote", request => request with { Text = "Synthetic note" });
        await fixture.ActAsync("hr", ordinary, "addTask", request => request with { Text = "Synthetic task" });
        var task = (await fixture.DetailAsync("hr", ordinary)).GetProperty("investigation").GetProperty("tasks")[0];
        await fixture.ActAsync("hr", ordinary, "setTaskCompletion", request => request with { TaskId = task.GetProperty("id").GetGuid(), Completed = true });
        var evidence = await fixture.UploadAsync("hr", ordinary, HttpStatusCode.OK);
        var revision = Revision(await fixture.DetailAsync("hr", ordinary));
        fixture.Adapters.FailNextPut = true;
        await fixture.UploadAsync("hr", ordinary, HttpStatusCode.ServiceUnavailable);
        detail = await fixture.DetailAsync("hr", ordinary);
        var investigation = detail.GetProperty("investigation");
        Require(Revision(detail) == revision && detail.GetProperty("evidence").GetArrayLength() == 1
            && investigation.GetProperty("notes")[0].GetProperty("text").GetString() == "Synthetic note"
            && investigation.GetProperty("tasks")[0].GetProperty("completedAt").GetDateTimeOffset() >= task.GetProperty("createdAt").GetDateTimeOffset()
            && fixture.Adapters.Objects.Count == 2, "A partial object write must preserve the previous records and clean up its own object.");
        await fixture.AssertDownloadAsync("hr", ordinary, evidence);

        var transfer = new StaffActionRequest("reportConflict", revision, Guid.NewGuid());
        var competing = transfer with { RetryToken = Guid.NewGuid() };
        var path = $"staff/cases/{ordinary}/actions";
        var attempts = await Task.WhenAll(fixture.SendAsync("hr", path, JsonContent.Create(transfer)),
            fixture.SendAsync("hr", path, JsonContent.Create(competing)));
        var winner = Array.FindIndex(attempts, attempt => attempt.Status == HttpStatusCode.OK);
        Require(winner >= 0 && attempts[1 - winner].Status == HttpStatusCode.NotFound
            && attempts[winner].Body == "{\"transferred\":true}", "Only one transfer may commit, without a restricted projection.");
        var replay = await fixture.SendAsync("hr", path, JsonContent.Create(winner == 0 ? transfer : competing));
        Require(replay == attempts[winner], "A transfer retry may replay only the redacted success receipt.");
        foreach (var former in new[] { "hr", "conflicted" })
        {
            Require((await fixture.GetAsync(former, Queue)).GetProperty("total").GetInt64() == 0, "Former staff must lose the queue row immediately.");
            await fixture.AssertDeniedAsync(former, ordinary, unknown, evidence, HttpStatusCode.NotFound);
        }
        await fixture.AssertDownloadAsync("independent", ordinary, evidence);
        await fixture.ClosureRaceAsync(ordinary);
        await fixture.AuditAndRetentionAsync(ordinary, evidence, anonymous);
        await fixture.TrackerMessagingAsync();
        await fixture.OversightPublicationAsync();
    }

    private static long Revision(JsonElement result) => result.GetProperty("revision").GetInt64();
    private static string CasePath(Guid id) => $"staff/cases/{id}";
    private static IntakeSubmission Submission(string mode, string conflict) => new(Version, mode, Category,
        new() { ["narrative"] = JsonSerializer.SerializeToElement("Synthetic restricted facts"),
            ["conflict"] = JsonSerializer.SerializeToElement(conflict) }, Guid.NewGuid().ToString("N"));

    private static IntakePolicy Intake() => new()
    {
        Version = Version, ReviewedRevision = Version, Jurisdiction = Version,
        Modes = [new("anonymous", "Synthetic anonymous disclosure.", false), new("named", "Synthetic named disclosure.", true)],
        Categories = [new(Category, "Synthetic category", [new("narrative", "What happened?", true, 250),
            new("conflict", "Case team involved?", true, 3, ["yes", "no"])])],
        Notices = ["Synthetic notice"], UrgentChannels = ["Synthetic urgent guidance"],
        Signals = [new(Category, new("conflict", "yes"), "fixture-conflict", true, Ordinary.Queue)],
        InitialStatus = "Fixture submitted", EmployeeGuidance = "Fixture receipt guidance", Independent = Independent, Fallback = Ordinary
    };

    private static PilotConfiguration Pilot() => new()
    {
        Enabled = true, SchemaVersion = 1, ReviewedRevision = Version, Jurisdiction = Version,
        AccessPrivacyEvidence = Version, AccessibilityEvidence = Version, RecoveryEvidence = Version, OperationsEvidence = Version,
        HrApproval = Version, LegalApproval = Version, PrivacyApproval = Version, SecurityApproval = Version
    };

    private static StaffAccess Access(IntakePolicy policy, IntakeRules rules, Adapters adapters) => new(Pilot(), policy, rules,
        new StaffPolicy { ReviewedRevision = Version, Jurisdiction = Version, Queues = [Ordinary, Independent], Priorities = [Priority] }, adapters);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed partial class Fixture(string runtime, string admin) : IAsyncDisposable
    {
        private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(15) };
        private readonly NpgsqlDataSource administration = NpgsqlDataSource.Create(admin);
        private WebApplication? host;
        public Adapters Adapters { get; } = new();
        public Clock Clock { get; } = new();

        public async Task StartAsync()
        {
            await using var empty = administration.CreateCommand("SELECT NOT EXISTS (SELECT 1 FROM case_data.case_record)");
            Require(await empty.ExecuteScalarAsync() is true, "The lifecycle fixture database must be empty.");
            var intake = Intake();
            var rules = new IntakeRules(intake);
            host = GrievanceHost.Build(["--ConnectionStrings:Grievance=" + runtime,
                "--Intake:RetrySecret=" + Convert.ToBase64String(new byte[32])], builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Services.AddSingleton<IOptions<PilotConfiguration>>(Options.Create(Pilot()));
                builder.Services.AddSingleton(rules);
                builder.Services.AddSingleton(Access(intake, rules, Adapters));
                builder.Services.AddSingleton<TimeProvider>(Clock);
                builder.Services.AddSingleton<ICorporateSessionValidator>(Adapters);
                builder.Services.AddSingleton<IPilotIntegrationReadiness>(Adapters);
                builder.Services.AddSingleton<IEmployeeCaseIdentity>(Adapters);
                builder.Services.AddSingleton<IIntakeIdentityRequestAuthorizer>(Adapters);
                builder.Services.AddSingleton<IApprovedWorkflowPolicies>(Adapters);
                builder.Services.AddSingleton<IApprovedEvidencePolicy>(Adapters);
                builder.Services.AddSingleton<IPrivateEvidenceObjects>(Adapters);
                builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(runtime));
                RegisterOversightFixture(builder, runtime, admin);
            });
            await host.StartAsync();
            client.BaseAddress = new Uri(host.Urls.Single() + "/api/v1/");
        }

        public async Task<(HttpStatusCode Status, string Body, string? Cache)> SendAsync(string actor, string path, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, path) { Content = content };
            request.Headers.Add("Synthetic-Session", actor);
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.CacheControl?.ToString());
        }

        private static JsonElement Json((HttpStatusCode Status, string Body, string? Cache) result, HttpStatusCode expected, string operation)
        {
            Require(result.Status == expected, $"Unexpected response for {operation}: {(int)result.Status}; expected {(int)expected}.");
            using var json = JsonDocument.Parse(result.Body);
            return json.RootElement.Clone();
        }

        public async Task<Guid> SubmitAsync(string mode, string conflict) => Json(
            await SendAsync("reporter", "employee/cases", JsonContent.Create(Submission(mode, conflict))),
            HttpStatusCode.Created, "intake").GetProperty("caseId").GetGuid();

        public async Task<JsonElement> GetAsync(string actor, string path) => Json(await SendAsync(actor, path), HttpStatusCode.OK, path);
        public Task<JsonElement> DetailAsync(string actor, Guid id) => GetAsync(actor, CasePath(id));

        public async Task ActAsync(string actor, Guid id, string action, Func<StaffActionRequest, StaffActionRequest>? configure = null)
        {
            var request = new StaffActionRequest(action, Revision(await DetailAsync(actor, id)), Guid.NewGuid());
            var response = await SendAsync(actor, CasePath(id) + "/actions", JsonContent.Create(configure?.Invoke(request) ?? request));
            Require(response.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, $"{action} failed with {(int)response.Status}.");
        }

        public async Task<Guid> UploadAsync(string actor, Guid id, HttpStatusCode expected)
        {
            using var multipart = new MultipartFormDataContent();
            var bytes = new StringContent("synthetic-evidence");
            bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            multipart.Add(bytes, "file", "evidence");
            using var request = new HttpRequestMessage(HttpMethod.Post, CasePath(id) + "/evidence") { Content = multipart };
            request.Headers.Add("Synthetic-Session", actor);
            request.Headers.Add("X-HRConnect-Upload", "1");
            using var response = await client.SendAsync(request);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var result = document.RootElement;
            Require(response.StatusCode == expected, $"Upload returned {(int)response.StatusCode}; expected {(int)expected}.");
            if (expected != HttpStatusCode.OK)
            {
                Require(!result.TryGetProperty("evidenceId", out _), "A failed upload must return no reference.");
                return Guid.Empty;
            }
            Require(result.GetProperty("status").GetString() == "available" && result.EnumerateObject().Count() == 2,
                "A successful upload exposes only status and an app reference.");
            return result.GetProperty("evidenceId").GetGuid();
        }

        public async Task AssertDownloadAsync(string actor, Guid id, Guid evidence)
        {
            var result = await SendAsync(actor, $"{CasePath(id)}/evidence/{evidence}");
            Require(result.Status == HttpStatusCode.OK && result.Body == "synthetic-evidence"
                && result.Cache?.Contains("no-store", StringComparison.Ordinal) == true, "The private saved URL must deliver non-cacheable bytes.");
        }

        public async Task SameAsync(string actor, string denied, string unknown, HttpStatusCode expected)
        {
            var result = await SendAsync(actor, denied);
            Require(result.Status == expected && result == await SendAsync(actor, unknown),
                $"Denied and unknown responses differ for {actor} ({expected}).");
            if (expected == HttpStatusCode.OK)
            {
                var page = Json(result, expected, "search");
                Require(page.GetProperty("total").GetInt64() == 0 && page.GetProperty("items").GetArrayLength() == 0
                    && page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null, "Scoped search leaked a match.");
            }
        }

        public async Task AssertDeniedAsync(string actor, Guid id, Guid unknown, Guid evidence, HttpStatusCode expected)
        {
            await SameAsync(actor, CasePath(id), CasePath(unknown), expected);
            await SameAsync(actor, $"{CasePath(id)}/evidence/{evidence}", $"{CasePath(unknown)}/evidence/{Guid.NewGuid()}", expected);
            await SameAsync(actor, $"{Queue}&search={id}", $"{Queue}&search={unknown}",
                expected == HttpStatusCode.Forbidden ? expected : HttpStatusCode.OK);
            var action = new StaffActionRequest("addNote", 0, Guid.NewGuid(), Text: "No write permitted");
            var denied = await SendAsync(actor, CasePath(id) + "/actions", JsonContent.Create(action));
            Require(denied.Status == expected && denied == await SendAsync(actor, CasePath(unknown) + "/actions", JsonContent.Create(action)),
                "Case action denials must not expose case existence.");
            var send = action with { Action = "sendMessage" };
            var sendDenied = await SendAsync(actor, CasePath(id) + "/actions", JsonContent.Create(send));
            Require(sendDenied.Status == expected && sendDenied == await SendAsync(actor,
                CasePath(unknown) + "/actions", JsonContent.Create(send)), "Message denials must not expose case existence.");
            await using var scope = host!.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<PostgresCaseStore>();
            var reference = actor is "hr" or "conflicted" ? (Guid?)Adapters.Reference(actor) : null;
            foreach (var target in new[] { id, unknown })
            {
                Require(await store.GuardStaffReadAsync<string>(reference, target, StaffPermission.ReadMessages, "message_read",
                    (_, _, _, _) => throw new InvalidOperationException("Denied message projection executed."), default) is null,
                    "Denied and unknown message reads must both be unavailable.");
                var write = await store.GuardStaffWriteAsync<string>(reference, target, StaffPermission.WriteMessages, "message_write", null,
                    (_, _) => throw new InvalidOperationException("Denied message write executed."), default);
                Require(write == (StaffActionStatus.Unavailable, null), "Denied and unknown message writes must both be unavailable.");
            }
        }

        /// <summary>ab71633e3b9745a5a5742419a59990ca / TASK-001 / AC-001: checks anonymous thread projections and case/message permissions over HTTP.</summary>
        public async Task AssertAnonymousThreadAsync(Guid id)
        {
            var path = $"employee/cases/{id}/messages";
            var message = new EmployeeMessageRequest("<b>Synthetic plain text</b>", Guid.NewGuid());
            var denied = await SendAsync("employee", path, JsonContent.Create(message));
            Require(denied.Status == HttpStatusCode.NotFound && denied == await SendAsync("employee",
                $"employee/cases/{Guid.NewGuid()}/messages", JsonContent.Create(message)), "Non-owner send must match unknown.");
            var receipt = Json(await SendAsync("reporter", path, JsonContent.Create(message)), HttpStatusCode.OK, "owner send");
            var staff = (await DetailAsync("independent", id)).GetProperty("messages")[0];
            Require(receipt.GetProperty("senderLabel").GetString() == "You"
                && staff.GetProperty("senderLabel").GetString() == "Reporter (anonymous)"
                && staff.GetProperty("text").GetString() == message.Text
                && staff.GetProperty("messageId").GetGuid() == receipt.GetProperty("messageId").GetGuid()
                && staff.EnumerateObject().Count() == 5
                && !(await DetailAsync("limited", id)).TryGetProperty("messages", out _)
                && (await SendAsync("hr", CasePath(id))).Status == HttpStatusCode.NotFound,
                "Only staff with current access and message permission can see the anonymous projection.");
        }

        /// <summary>ab71633e3b9745a5a5742419a59990ca / TASK-001 / AC-002: exercises committed sends, rollback, replay and the close-race loser against PostgreSQL.</summary>
        public async Task ClosureRaceAsync(Guid id)
        {
            await using var scope = host!.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<PostgresCaseStore>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var open = await DetailAsync("independent", id);
            var path = $"employee/cases/{id}/messages";
            var reporter = new EmployeeMessageRequest("Synthetic reporter message", Guid.NewGuid());
            Require((await SendAsync("reporter", path, JsonContent.Create(reporter with { Text = "  " }))).Status
                == HttpStatusCode.BadRequest, "Blank text must not consume a retry token or create a message.");
            var checks = 0;
            Require(await store.SendEmployeeMessageAsync(id, new("Synthetic rolled-back message", Guid.NewGuid()),
                _ => Task.FromResult(++checks < 3), timeout.Token) is NotFound<ApiError>,
                "Loss of ownership between staging and commit must roll back the message.");
            var sent = await SendAsync("reporter", path, JsonContent.Create(reporter));
            var first = Json(sent, HttpStatusCode.OK, "owner send").GetProperty("messageId").GetGuid();
            Require(sent == await SendAsync("reporter", path, JsonContent.Create(reporter))
                && (await SendAsync("reporter", path, JsonContent.Create(reporter with { Text = "Changed retry" }))).Status
                    == HttpStatusCode.Conflict, "An exact retry must return the original message and changed text must not commit.");
            var staffAction = new StaffActionRequest("sendMessage", Revision(open) + 1, Guid.NewGuid(), Text: "Synthetic staff reply");
            var staffPath = CasePath(id) + "/actions";
            var staffSent = await SendAsync("independent", staffPath, JsonContent.Create(staffAction));
            var second = Json(staffSent, HttpStatusCode.OK, "staff send").GetProperty("messageId").GetGuid();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = await DetailAsync("independent", id);
            Require(Revision(before) == Revision(open) + 2
                && before.GetProperty("messages")[0].GetProperty("senderLabel").GetString() == NamedLabel,
                "Only the two committed sends may advance the revision; authorized staff may see the named label.");
            var send = store.SendEmployeeMessageAsync(id, new("Synthetic close-race loser", Guid.NewGuid()), async token =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                return true;
            }, timeout.Token);
            try
            {
                await entered.Task.WaitAsync(timeout.Token);
                await ActAsync("independent", id, "close", request => request with { InternalResolution = "Synthetic private resolution" });
            }
            finally
            {
                release.TrySetResult();
                Require(await send is Conflict<ApiError> { Value.Code: "case_closed" },
                    "An in-flight employee send must lose to committed closure.");
            }
            var after = await DetailAsync("independent", id);
            var staffSend = Json(await SendAsync("independent", staffPath, JsonContent.Create(staffAction with
            {
                ExpectedRevision = Revision(after), RetryToken = Guid.NewGuid()
            })), HttpStatusCode.Conflict, "closed send");
            var receipt = await GetAsync("reporter", $"employee/cases/{id}");
            var messages = receipt.GetProperty("messages");
            var closed = await GetAsync("independent", $"staff/queues?status=closed&search={id}");
            Require(staffSend.GetProperty("code").GetString() == "case_closed" && after.GetProperty("closed").GetBoolean()
                && Revision(after) == Revision(before) + 1 && receipt.GetProperty("status").GetString() == "Fixture closed"
                && !receipt.GetRawText().Contains("Synthetic private resolution") && closed.GetProperty("total").GetInt64() == 1
                && !receipt.GetProperty("canCompose").GetBoolean() && receipt.GetProperty("closureGuidance").GetString() == "Synthetic closure guidance"
                && messages.GetArrayLength() == 2 && messages[0].GetProperty("messageId").GetGuid() == first
                && messages[1].GetProperty("messageId").GetGuid() == second
                && messages[1].GetProperty("senderLabel").GetString() == "Case staff"
                && staffSent == await SendAsync("independent", staffPath, JsonContent.Create(staffAction))
                && sent == await SendAsync("reporter", path, JsonContent.Create(reporter)),
                "Closed history must contain exactly the committed messages in order and allow only authorized replays.");
        }

        public async Task AuditAndRetentionAsync(Guid id, Guid evidence, Guid anonymous)
        {
            await using var audit = administration.CreateCommand("""
                SELECT count(*) FILTER (WHERE actor_reference = @former AND result = 'Denied' AND resource_reference IS NULL) > 0
                    AND count(*) FILTER (WHERE actor_reference = @current AND result = 'Allowed' AND resource_reference = @evidence) = 1
                    AND count(*) FILTER (WHERE result = 'Denied' AND resource_reference IS NOT NULL) = 0
                FROM case_audit.staff_event WHERE action = 'EvidenceRead'
                """);
            audit.Parameters.AddWithValue("former", Adapters.Reference("hr"));
            audit.Parameters.AddWithValue("current", Adapters.Reference("independent"));
            audit.Parameters.AddWithValue("evidence", evidence);
            Require(await audit.ExecuteScalarAsync() is true, "Restricted audit must record both outcomes but omit denied targets.");
            await using var scope = host!.Services.CreateAsyncScope();
            var runtimeSource = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
            await using var denied = runtimeSource.CreateCommand("SELECT count(*) FROM case_audit.staff_event");
            try
            {
                await denied.ExecuteScalarAsync();
                throw new InvalidOperationException("Runtime may append restricted audit but must not read it.");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.InsufficientPrivilege) { }

            await using var hold = administration.CreateCommand("""
                UPDATE case_data.evidence SET on_hold = @held, retain_until = clock_timestamp() - interval '1 second'
                WHERE case_id = @case AND evidence_id = @evidence
                """);
            hold.Parameters.AddWithValue("held", true);
            hold.Parameters.AddWithValue("case", id);
            hold.Parameters.AddWithValue("evidence", evidence);
            Require(await hold.ExecuteNonQueryAsync() == 1, "The fixture owner must be able to place a hold.");
            var maintenance = scope.ServiceProvider.GetRequiredService<IEvidenceMaintenance>();
            var reference = new CaseEvidenceReference(id, evidence);
            Require(!await maintenance.ReconcileOneAsync(default) && Adapters.Objects.ContainsKey(reference), "Hold must prevent expiry cleanup.");
            await SameAsync("hr", $"{CasePath(id)}/evidence/{evidence}", $"{CasePath(Guid.NewGuid())}/evidence/{evidence}", HttpStatusCode.NotFound);
            hold.Parameters["held"].Value = false;
            await hold.ExecuteNonQueryAsync();
            Adapters.FailNextDelete = true;
            try
            {
                await maintenance.ReconcileOneAsync(default);
                throw new InvalidOperationException("The fixture interruption should abort reconciliation.");
            }
            catch (IOException)
            {
                Require(Adapters.Objects.ContainsKey(reference), "The interrupted deletion must leave the object in place for retry.");
            }
            Require(await maintenance.ReconcileOneAsync(default) && !Adapters.Objects.ContainsKey(reference)
                && !await maintenance.ReconcileOneAsync(default), "Reconciliation must recover after interruption and then be a no-op.");
            Require((await DetailAsync("independent", anonymous)).GetProperty("namedReporter").ValueKind == JsonValueKind.Null,
                "Maintenance must not change anonymous identity visibility.");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            if (host is not null) await host.DisposeAsync();
            await administration.DisposeAsync();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Adapters : ICorporateSessionValidator, ICurrentStaffDirectory, IPilotIntegrationReadiness,
        IEmployeeCaseIdentity, IIntakeIdentityRequestAuthorizer, IApprovedWorkflowPolicies, IApprovedWorkflowPolicy,
        IApprovedEvidencePolicy, IPrivateEvidenceObjects
    {
        private readonly Dictionary<string, Guid> references = new[] { "reporter", "employee", "hr", "conflicted", "independent", "limited", "oversight", "operator" }
            .Concat(["oversight-staff", "oversight-operator"])
            .ToDictionary(actor => actor, _ => Guid.NewGuid());
        private readonly ConcurrentDictionary<Guid, ReporterLink> links = new();
        public ConcurrentDictionary<CaseEvidenceReference, byte[]> Objects { get; } = new();
        public bool FailNextPut { get; set; }
        public bool FailNextDelete { get; set; }
        public Guid Reference(string actor) => references[actor];
        public Guid ReporterReference(Guid caseId) => links[caseId].ReporterReference;
        public StaffActor Actor(string actor) => new(Reference(actor), Membership(actor)!);
        private static StaffMembership? Membership(string actor) => actor switch
        {
            "hr" => new(true, All, [Ordinary.Grant]),
            "conflicted" => new(true, All, [Ordinary.Grant, Independent.Grant]),
            "independent" => new(true, All, [Independent.Grant]),
            "limited" => new(true, StaffPermission.Read, [Independent.Grant]),
            _ => null
        };
        public ValueTask<StaffMembership?> ReadCurrentAsync(Guid reference, CancellationToken token) =>
            ValueTask.FromResult(Membership(references.Single(pair => pair.Value == reference).Key));
        public ValueTask<ClaimsPrincipal?> ValidateAsync(HttpContext context, CancellationToken token)
        {
            var actor = context.Request.Headers["Synthetic-Session"].ToString();
            if (!references.TryGetValue(actor, out var reference)) return ValueTask.FromResult<ClaimsPrincipal?>(null);
            var roles = actor switch
            {
                "reporter" or "employee" => new[] { "employee" },
                "oversight" => new[] { "oversight" },
                "oversight-staff" => new[] { "oversight", "case_staff" },
                "oversight-operator" => new[] { "oversight", "operator" },
                "operator" => new[] { "operator", "case_staff" },
                _ => new[] { "case_staff" }
            };
            return ValueTask.FromResult<ClaimsPrincipal?>(new(new ClaimsIdentity(roles.Select(role => new Claim(ClaimTypes.Role, role))
                .Concat([new(EvidenceDelivery.GrievanceActorReferenceClaim, reference.ToString()), new("pilot_eligibility", "current")]), "synthetic")));
        }
        public bool IsReady(PilotConfiguration configuration) => true;
        public ValueTask<bool> AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken token) => ValueTask.FromResult(false);
        private static bool IsReporter(HttpContext context) => context.Request.Headers["Synthetic-Session"].ToString() == "reporter";
        public Task<bool> IsEligibleAsync(HttpContext context, CancellationToken token) => Task.FromResult(context.User.IsInRole("employee"));
        public Task<bool> OwnsAsync(HttpContext context, Guid id, CancellationToken token) => Task.FromResult(IsReporter(context) && links.ContainsKey(id));
        public Task<Guid[]?> ListOwnedAsync(HttpContext context, CancellationToken token) => Task.FromResult<Guid[]?>(IsReporter(context) ? links.Keys.ToArray() : []);
        public Task<ReporterLink?> LinkAsync(HttpContext context, Guid id, bool named, CancellationToken token) =>
            Task.FromResult<ReporterLink?>(IsReporter(context) ? links.GetOrAdd(id, _ => new(Guid.NewGuid(), named ? NamedLabel : null)) : null);
        string IApprovedWorkflowPolicy.Version => Version;
        public IApprovedWorkflowPolicy ForSubmission(WorkflowSubmission submission) => this;
        public IApprovedWorkflowPolicy? Find(string version) => version == Version ? this : null;
        public bool IsMeasurementEligible(WorkflowSubmission submission) => true;
        public DateTimeOffset AcknowledgmentDeadline(WorkflowSubmission submission) => submission.SubmittedAt.AddMinutes(10);
        public bool SupportsComplexity(string complexity) => complexity == Complexity;
        public IReadOnlyList<string> ApprovedComplexities => [Complexity];
        public DateTimeOffset ResolutionDeadline(ResolutionDeadlineInput input) => input.ChangedAt.AddHours(2);
        public ClosedEmployeeStatus ClosedStatus(WorkflowSubmission submission) => new("Fixture closed", "Synthetic closure guidance");
        public ApprovedEvidenceRules ForPilot(string revision, string jurisdiction) => new(Version, 64, ["application/pdf"], TimeSpan.FromMinutes(2), TimeSpan.FromDays(1));
        public ValueTask<bool> IsSafeAsync(ReadOnlyMemory<byte> content, string mediaType, CancellationToken token) => ValueTask.FromResult(true);
        public Task PutNewAsync(CaseEvidenceReference reference, ReadOnlyMemory<byte> content, CancellationToken token)
        {
            Require(Objects.TryAdd(reference, content.ToArray()), "Duplicate object reference.");
            if (!FailNextPut) return Task.CompletedTask;
            FailNextPut = false;
            return Task.FromException(new IOException("Synthetic partial object write."));
        }
        public Task DeleteIfPresentAsync(CaseEvidenceReference reference, CancellationToken token)
        {
            if (FailNextDelete)
            {
                FailNextDelete = false;
                return Task.FromException(new IOException("Synthetic deletion outage."));
            }
            Objects.TryRemove(reference, out _);
            return Task.CompletedTask;
        }
        public ValueTask<Stream?> OpenReadAsync(CaseEvidenceReference reference, CancellationToken token) =>
            ValueTask.FromResult<Stream?>(Objects.TryGetValue(reference, out var bytes) ? new MemoryStream(bytes) : null);
    }
}
