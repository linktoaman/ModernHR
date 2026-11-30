using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;
using HRConnect.Identity.Eligibility;
using HRConnect.Identity.Persistence;
using HRConnect.Identity.Sessions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

await using var fixture = new IntakeFixture();
await fixture.StartAsync();
await SnapshotAndSessionAsync(fixture);
await ModesAndIsolationAsync(fixture);
await InterruptedSubmissionAsync(fixture);

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 TASK-004 AC-007: rejects invalid snapshots and unauthorized sessions; restores access only on complete refresh.</summary>
static async Task SnapshotAndSessionAsync(IntakeFixture fixture)
{
    var now = fixture.Clock.Now;
    var rows = fixture.Employees.Values.Select(employee => new HrEligibilityRow(employee.Id, true)).ToArray();
    var complete = new HrEligibilityBatch(1, now, true, rows.Length, rows);
    await Reply(fixture.Request("intake"), HttpStatusCode.Forbidden);
    foreach (var invalid in new[]
    {
        complete with { Complete = false }, complete with { ExpectedCount = rows.Length + 1 },
        complete with { Rows = [rows[0], rows[0]] }, complete with { Rows = [rows[0], new("bad\tidentifier", true)] },
        complete with { AsOf = now.AddMinutes(1) }, complete with { Revision = 0 }
    })
    {
        Ensure(!await fixture.ImportAsync(invalid) && fixture.Hr.Active is null, "Malformed snapshots cannot activate.");
    }
    Ensure(await fixture.ImportAsync(complete), "A complete snapshot must activate.");
    Ensure(!await fixture.ImportAsync(complete with { Revision = 2, ExpectedCount = 3 }) && fixture.Hr.Active?.Revision == 1,
        "A partial refresh must not replace the active revision.");
    await Reply(fixture.Request("intake"), HttpStatusCode.OK);
    await Reply(fixture.Request("intake", "unknown"), HttpStatusCode.Unauthorized);
    await Reply(fixture.Internal("eligibility", null), HttpStatusCode.Unauthorized);
    await Reply(fixture.Internal("link-named", "employee-only"), HttpStatusCode.Forbidden);
    await Reply(fixture.Internal("owned-cases", "staff-only"), HttpStatusCode.Forbidden);
    fixture.Iam.Revoked = true;
    await Reply(fixture.Request("intake"), HttpStatusCode.Forbidden);
    fixture.Iam.Revoked = false;
    fixture.Clock.Now = now.AddHours(1);
    await Reply(fixture.Request("intake"), HttpStatusCode.Forbidden);
    var refreshed = complete with { Revision = 2, AsOf = fixture.Clock.Now };
    Ensure(await fixture.ImportAsync(refreshed with { Rows = [rows[0], rows[1] with { Eligible = false }] }),
        "A fresh complete revision must restore only included and eligible employees.");
    await Reply(fixture.Request("intake"), HttpStatusCode.OK);
    await Reply(fixture.Request("intake", "other"), HttpStatusCode.Forbidden);
    Ensure(await fixture.ImportAsync(refreshed with { Revision = 3 }), "Restore both synthetic employees for isolation checks.");
}

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 TASK-004 AC-007: checks both modes, opaque wrong-owner denial, grants and anonymous write/response isolation.</summary>
static async Task ModesAndIsolationAsync(IntakeFixture fixture)
{
    var employee = fixture.Employees["owner"];
    var invalid = await Reply(fixture.Request("cases", body: Submission("anonymous", "", "yes")), HttpStatusCode.BadRequest);
    Ensure(invalid.Contains("validation_failed") && fixture.Cases.Rows.IsEmpty, "Invalid fields cannot reserve a case.");
    var references = new HashSet<Guid>();
    foreach (var notes in new[] { "Uneven shifts & a quoted \"handoff\"", "Break coverage\nReview — café 🧪" })
    {
        var input = Submission("anonymous", notes, "yes");
        var receipt = await Reply(fixture.Request("cases", body: input), HttpStatusCode.Created);
        var caseId = ReadId(receipt);
        var surfaces = await Reenter(fixture, receipt);
        var record = fixture.Cases.Rows.Values.Single(row => row.Id == caseId);
        var wire = fixture.Wire.LinkBodies.Last();
        using var document = JsonDocument.Parse(wire);
        Ensure(document.RootElement.EnumerateObject().Select(property => property.Name).SequenceEqual(["reporterReference"]),
            "An anonymous link must return only a case-scoped reference.");
        Ensure(record.Link is { NamedLabel: null } link && references.Add(link.ReporterReference)
            && record.Access == new QueueAccess("independent", "independent-reader") && record.Decision.Answers["narrative"] == notes,
            "Preserve authored text; activate only the independent grant and a unique anonymous reference.");
        foreach (var surface in surfaces.Concat([receipt, JsonSerializer.Serialize(record), wire]).Concat(fixture.Logs.Entries))
        {
            Ensure(!new[] { employee.Id, employee.Label, employee.Actor.ToString(), "owner-session-canary" }
                .Any(canary => surface.Contains(canary, StringComparison.OrdinalIgnoreCase)),
                "Anonymous grievance-side data cannot include system-injected employee identity.");
        }
        var linkCount = fixture.Wire.LinkBodies.Count;
        Ensure(await Reply(fixture.Request("cases", body: input), HttpStatusCode.Created) == receipt
            && fixture.Wire.LinkBodies.Count == linkCount, "An identical replay must not relink or produce a new receipt.");
        await Reply(fixture.Request("cases", body: input with { Mode = "named" }), HttpStatusCode.Conflict);
    }
    var named = await Reply(fixture.Request("cases", body: Submission("named", "Named synthetic report", "no")), HttpStatusCode.Created);
    var namedRecord = fixture.Cases.Rows.Values.Single(row => row.Id == ReadId(named));
    Ensure(namedRecord.Link?.NamedLabel == employee.Label && namedRecord.Access == new QueueAccess("fallback", "fallback-reader"),
        "The approved named label and fallback grant must be recorded when there is no assigned owner.");
    await Reenter(fixture, named);
}

static async Task<string[]> Reenter(IntakeFixture fixture, string receipt)
{
    var caseId = ReadId(receipt);
    var returned = await Reply(fixture.Request($"cases/{caseId}"), HttpStatusCode.OK);
    var list = await Reply(fixture.Request("cases"), HttpStatusCode.OK);
    var denied = await Reply(fixture.Request($"cases/{caseId}", "other"), HttpStatusCode.NotFound);
    var absent = await Reply(fixture.Request($"cases/{Guid.NewGuid()}", "other"), HttpStatusCode.NotFound);
    var otherList = await Reply(fixture.Request("cases", "other"), HttpStatusCode.OK);
    using var detail = JsonDocument.Parse(returned);
    using var submission = JsonDocument.Parse(receipt);
    using var summary = JsonDocument.Parse(list);
    Ensure(ReadId(returned) == caseId && detail.RootElement.GetProperty("canCompose").GetBoolean()
        && detail.RootElement.GetProperty("status").GetString() == submission.RootElement.GetProperty("status").GetString()
        && detail.RootElement.GetProperty("messages").GetArrayLength() == 0
        && summary.RootElement.EnumerateArray().Any(item => item.GetProperty("caseId").GetGuid() == caseId)
        && !summary.RootElement[0].TryGetProperty("guidance", out _) && denied == absent && otherList == "[]",
        "Owner reads and lists must succeed, and wrong-owner denial must match the missing envelope.");
    return [returned, list, denied, otherList];
}

/// <summary>b787f3d5b5b6414a862a7ce9e83f9693 TASK-004 AC-007: retries each linkage interruption without early read access, duplicate activation or ordinary HR access.</summary>
static async Task InterruptedSubmissionAsync(IntakeFixture fixture)
{
    foreach (var boundary in Enum.GetValues<Boundary>().Where(value => value != Boundary.None))
    {
        var input = Submission("anonymous", $"Synthetic interrupted report: {boundary}", "yes");
        var previous = fixture.Cases.Rows.Values.Select(row => row.Id).ToHashSet();
        fixture.Faults.Next = boundary;
        await Reply(fixture.Request("cases", body: input), HttpStatusCode.ServiceUnavailable);
        var row = fixture.Cases.Rows.Values.Single(record => !previous.Contains(record.Id));
        if (boundary != Boundary.AfterActivation)
        {
            Ensure(row.Link is null && row.Access is null, "Before activation there must be no live grant or reporter reference.");
            await Reply(fixture.Request($"cases/{row.Id}"), HttpStatusCode.NotFound);
            var list = await Reply(fixture.Request("cases"), HttpStatusCode.OK);
            Ensure(!list.Contains(row.Id.ToString()), "A pending reservation must not appear in the owner list.");
        }
        var receipt = await Reply(fixture.Request("cases", body: input), HttpStatusCode.Created);
        Ensure(ReadId(receipt) == row.Id && fixture.Cases.Rows.Count == previous.Count + 1 && row.Writes == 1
            && row.Access?.Queue == "independent" && fixture.Hr.Links[row.Id].Reference == row.Link?.ReporterReference,
            "Retry must recover the same case and identity link, activate once and grant only independent access.");
    }
}

static IntakeSubmission Submission(string mode, string notes, string conflict) => new("synthetic-v1", mode, "example",
    new() { ["narrative"] = JsonSerializer.SerializeToElement(notes), ["conflict"] = JsonSerializer.SerializeToElement(conflict) },
    Guid.NewGuid().ToString("N"));

static Guid ReadId(string payload)
{
    using var document = JsonDocument.Parse(payload);
    return document.RootElement.GetProperty("caseId").GetGuid();
}

static async Task<string> Reply(Task<HttpResponseMessage> pending, HttpStatusCode status)
{
    using var response = await pending;
    Ensure(response.StatusCode == status, $"Expected HTTP {status}; received {response.StatusCode}.");
    Ensure(response.Headers.CacheControl?.NoStore == true, "Case and identity responses must not be cached.");
    return await response.Content.ReadAsStringAsync();
}

static void Ensure(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

internal enum Boundary { None, AfterReservation, BeforeLink, AfterLink, BeforeOwnership, BeforeActivation, AfterActivation }

internal sealed class Faults
{
    public Boundary Next { get; set; }

    public void Hit(Boundary boundary)
    {
        if (Next != boundary) return;
        Next = Boundary.None;
        throw new TimeoutException($"Synthetic interruption: {boundary}.");
    }
}

internal sealed class IntakeFixture : IAsyncDisposable
{
    private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
    private WebApplication? identity;
    private WebApplication? grievance;

    public IntakeFixture()
    {
        Hr = new(Clock);
        Cases = new(Faults);
        Wire = new(Faults);
        Iam = new(Employees, Clock);
    }

    public Dictionary<string, Employee> Employees { get; } = new()
    {
        ["owner"] = new("fixture.7ef533@invalid.example", "Synthetic Casey Canary", Guid.NewGuid(), "owner-session-canary"),
        ["other"] = new("fixture.f806e9@invalid.example", "Synthetic Morgan Canary", Guid.NewGuid(), "other-session-canary")
    };
    public FixtureClock Clock { get; } = new();
    public Faults Faults { get; } = new();
    public IdentityMemory Hr { get; }
    public CaseMemory Cases { get; }
    public IdentityWire Wire { get; }
    public FixtureIam Iam { get; }
    public CaptureLogs Logs { get; } = new();

    public async Task StartAsync()
    {
        identity = IdentityHost.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Pilot:Enabled"] = "true", ["Identity:Pilot:SessionMaximumAge"] = "00:10:00",
                ["Identity:Pilot:SnapshotMaximumAge"] = "01:00:00", ["Identity:Pilot:ImportInterval"] = "00:20:00"
            });
            var worker = builder.Services.Single(service => service.ServiceType == typeof(IHostedService)
                && service.ImplementationType?.Name == "EligibilityImportWorker");
            builder.Services.Remove(worker);
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.AddSingleton<IApprovedHrEligibilitySource>(Hr);
            builder.Services.AddSingleton<IIdentityStore>(Hr);
            builder.Services.AddSingleton<IApprovedCorporateIam>(Iam);
            builder.Services.AddSingleton<IApprovedWorkloadValidator>(Iam);
            builder.Services.AddSingleton<IApprovedIdentityPilot, Ready>();
        });
        await identity.StartAsync();
        var address = new Uri(identity.Urls.Single());
        grievance = GrievanceHost.Build([
            "--Intake:IdentityOrigin=https://synthetic.invalid",
            $"--Intake:RetrySecret={Convert.ToBase64String(new byte[32])}"
        ], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Pilot:Enabled"] = "true", ["Pilot:SchemaVersion"] = "1",
                ["Pilot:ReviewedRevision"] = "synthetic-v1", ["Pilot:Jurisdiction"] = "fixture",
                ["Pilot:AccessPrivacyEvidence"] = "fixture", ["Pilot:AccessibilityEvidence"] = "fixture",
                ["Pilot:RecoveryEvidence"] = "fixture", ["Pilot:OperationsEvidence"] = "fixture",
                ["Pilot:HrApproval"] = "fixture", ["Pilot:LegalApproval"] = "fixture",
                ["Pilot:PrivacyApproval"] = "fixture", ["Pilot:SecurityApproval"] = "fixture"
            });
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(Logs);
            builder.Services.AddSingleton<TimeProvider>(Clock);
            builder.Services.AddSingleton<ICaseStore>(Cases);
            builder.Services.AddSingleton(new IntakeRules(Policy()));
            builder.Services.AddSingleton<IPilotIntegrationReadiness, Ready>();
            builder.Services.AddSingleton<ICorporateSessionValidator>(Iam);
            builder.Services.AddSingleton<IIntakeIdentityRequestAuthorizer>(Iam);
            builder.Services.AddHttpClient("grievance-intake-identity", http => http.BaseAddress = address)
                .AddHttpMessageHandler(() => Wire);
        });
        await grievance.StartAsync();
    }

    public async Task<bool> ImportAsync(HrEligibilityBatch batch)
    {
        Hr.Batch = batch;
        using var scope = identity!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<EligibilityImport>().ImportAsync(default);
    }

    public async Task<HttpResponseMessage> Request(string path, string employee = "owner", object? body = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
            $"{grievance!.Urls.Single()}/api/v1/employee/{path}");
        request.Headers.Add("Synthetic-Browser-Session", employee);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    public async Task<HttpResponseMessage> Internal(string path, string? workload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{identity!.Urls.Single()}/internal/v1/identity/{path}");
        if (workload is not null) request.Headers.Add("Synthetic-Workload", workload);
        request.Headers.Add("Identity-Employee-Assertion", Employees["owner"].Assertion);
        if (path == "link-named") request.Content = JsonContent.Create(new { caseId = Guid.NewGuid() });
        return await client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        if (grievance is not null) await grievance.DisposeAsync();
        if (identity is not null) await identity.DisposeAsync();
    }

    private static IntakePolicy Policy() => new()
    {
        Version = "synthetic-v1", ReviewedRevision = "synthetic-v1", Jurisdiction = "fixture",
        Modes = [new("named", "Synthetic named disclosure.", true), new("anonymous", "Synthetic anonymous disclosure.", false)],
        Categories = [new("example", "Synthetic category",
            [new("narrative", "What happened?", true, 250), new("conflict", "Case team involved?", true, 3, ["yes", "no"])])],
        Notices = ["Synthetic notice only."], UrgentChannels = ["Synthetic urgent direction only."],
        Signals = [new("example", new("conflict", "yes"), "known-conflict", true, "ordinary-hr")],
        InitialStatus = "Submitted", EmployeeGuidance = "Synthetic receipt guidance.",
        Independent = new("independent", "independent-reader"), Fallback = new("fallback", "fallback-reader")
    };

    private sealed class Ready : IApprovedIdentityPilot, IPilotIntegrationReadiness
    {
        public bool IsReady() => true;
        public bool IsReady(PilotConfiguration configuration) => true;
    }
}

internal sealed record Employee(string Id, string Label, Guid Actor, string Assertion);

internal sealed class FixtureClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FixtureIam(Dictionary<string, Employee> employees, FixtureClock clock)
    : ICorporateSessionValidator, IApprovedCorporateIam, IApprovedWorkloadValidator, IIntakeIdentityRequestAuthorizer
{
    public bool Revoked { get; set; }

    ValueTask<ClaimsPrincipal?> ICorporateSessionValidator.ValidateAsync(HttpContext context, CancellationToken token) =>
        ValueTask.FromResult(employees.TryGetValue(context.Request.Headers["Synthetic-Browser-Session"].ToString(), out var employee)
            ? Principal(new(ClaimTypes.Role, "employee"), new("pilot_eligibility", "current"),
                new(EvidenceDelivery.GrievanceActorReferenceClaim, employee.Actor.ToString()), new("fixture-assertion", employee.Assertion))
            : null);

    ValueTask<ClaimsPrincipal?> IApprovedWorkloadValidator.ValidateAsync(HttpContext context, CancellationToken token) =>
        ValueTask.FromResult<ClaimsPrincipal?>(context.Request.Headers["Synthetic-Workload"].ToString() switch
        {
            "intake" => Principal(new("identity_scope", "identity.internal"), new("identity_scope", "identity.employee"),
                new("identity_scope", "identity.named-submission"), new("fixture-delegation", "trusted")),
            "employee-only" => Principal(new("identity_scope", "identity.internal"), new("identity_scope", "identity.employee")),
            "staff-only" => Principal(new Claim("identity_scope", "identity.internal")),
            _ => null
        });

    public ValueTask<ValidatedEmployeeSession?> ValidateCurrentAsync(string assertion, ClaimsPrincipal workload,
        bool namedSubmission, CancellationToken token)
    {
        var employee = employees.Values.SingleOrDefault(candidate => candidate.Assertion == assertion);
        return ValueTask.FromResult(employee is null || Revoked || !workload.HasClaim("fixture-delegation", "trusted")
            ? null : new ValidatedEmployeeSession(employee.Id, clock.Now, clock.Now.AddMinutes(5), namedSubmission ? employee.Label : null));
    }

    public ValueTask<bool> AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken token)
    {
        if (context.User.FindFirst("fixture-assertion") is not { } scoped) return ValueTask.FromResult(false);
        request.Headers.Add("Synthetic-Workload", "intake");
        request.Headers.Add("Identity-Employee-Assertion", scoped.Value);
        return ValueTask.FromResult(true);
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "fixture"));
}

internal sealed record IdentityLink(string Owner, Guid Reference, bool Named);

internal sealed class IdentityMemory(FixtureClock clock) : IIdentityStore, IApprovedHrEligibilitySource
{
    public EligibilitySnapshot? Active { get; private set; }
    public HrEligibilityBatch? Batch { get; set; }
    public ConcurrentDictionary<Guid, IdentityLink> Links { get; } = new();

    public ValueTask<HrEligibilityBatch?> ReadAsync(CancellationToken token) => ValueTask.FromResult(Batch);

    public Task<bool> PublishAsync(EligibilitySnapshot snapshot, CancellationToken token)
    {
        if (Active is { } active && active.Revision >= snapshot.Revision) return Task.FromResult(false);
        Active = snapshot;
        return Task.FromResult(true);
    }

    public Task<DateTimeOffset?> ReadActiveTimestampAsync(CancellationToken token) => Task.FromResult(Active?.AsOf);

    public Task<TResult?> ForEligibleAccountAsync<TResult>(string employeeId,
        Func<IEligibleCaseAccess, CancellationToken, Task<TResult?>> operation, CancellationToken token) where TResult : class =>
        Active is { } active && EligibilitySnapshot.IsFresh(active.AsOf, clock.Now, TimeSpan.FromHours(1))
            && active.Rows.Any(row => row.EmployeeId == employeeId && row.Eligible)
            ? operation(new Account(employeeId, Links), token) : Task.FromResult<TResult?>(null);

    private sealed class Account(string owner, ConcurrentDictionary<Guid, IdentityLink> links) : IEligibleCaseAccess
    {
        public Task<Guid?> LinkAsync(Guid caseId, Guid reference, bool named, CancellationToken token)
        {
            var link = links.GetOrAdd(caseId, new IdentityLink(owner, reference, named));
            return Task.FromResult<Guid?>(link.Owner == owner && link.Named == named ? link.Reference : null);
        }

        public Task<bool> OwnsAsync(Guid caseId, CancellationToken token) =>
            Task.FromResult(links.TryGetValue(caseId, out var link) && link.Owner == owner);

        public Task<IReadOnlyList<Guid>> ListAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<Guid>>(
            links.Where(entry => entry.Value.Owner == owner).Select(entry => entry.Key).ToArray());
    }
}

internal sealed class CaseMemory(Faults faults) : ICaseStore
{
    public ConcurrentDictionary<string, Row> Rows { get; } = new();

    public sealed record Row(Guid Id, byte[] Fingerprint, string Stamp, IntakeDecision Decision, EmployeeCase Receipt)
    {
        public ReporterLink? Link { get; set; }
        public QueueAccess? Access { get; set; }
        public int Writes { get; set; }
        public StagedCase Stage() => new(Id, Fingerprint, Stamp, Decision.Mode.Named, Link is not null);
    }

    public Task<StagedCase?> FindRetryAsync(byte[] retryKey, CancellationToken token) =>
        Task.FromResult(Rows.GetValueOrDefault(Convert.ToHexString(retryKey))?.Stage());

    public Task<StagedCase> StageAsync(byte[] retryKey, byte[] fingerprint, Guid caseId, DateTimeOffset submittedAt,
        string policyVersion, string policyStamp, IntakeDecision decision, string status, string guidance, CancellationToken token)
    {
        var row = Rows.GetOrAdd(Convert.ToHexString(retryKey), new Row(caseId, fingerprint, policyStamp, decision,
            new EmployeeCase(caseId, decision.CategoryId, status, decision.Mode.Id, submittedAt, guidance)));
        faults.Hit(Boundary.AfterReservation);
        return Task.FromResult(row.Stage());
    }

    public Task ActivateAsync(Guid caseId, ReporterLink link, CancellationToken token)
    {
        faults.Hit(Boundary.BeforeActivation);
        var row = Rows.Values.Single(caseRow => caseRow.Id == caseId);
        row.Writes++;
        row.Link = link;
        row.Access = row.Decision.InitialAccess;
        faults.Hit(Boundary.AfterActivation);
        return Task.CompletedTask;
    }

    public Task<EmployeeCase?> ReadAsync(Guid caseId, CancellationToken token) =>
        Task.FromResult(Rows.Values.SingleOrDefault(row => row.Id == caseId && row.Link is not null)?.Receipt);

    public async Task<TrackerDetail?> ReadTrackerAsync(Guid caseId, CancellationToken token) =>
        await ReadAsync(caseId, token) is { } item ? new(item.CaseId, item.CategoryId, item.Status, item.Mode,
            item.SubmittedAt, new(item.SubmittedAt, null, null), [], true, null) : null;

    public Task<IReadOnlyList<EmployeeCase>> ListAsync(Guid[] caseIds, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<EmployeeCase>>(Rows.Values.Where(row => row.Link is not null && caseIds.Contains(row.Id))
            .Select(row => row.Receipt).ToArray());
}

internal sealed class IdentityWire(Faults faults) : DelegatingHandler
{
    public ConcurrentQueue<string> LinkBodies { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var operation = request.RequestUri!.Segments.Last();
        var link = operation is "link" or "link-named";
        if (link) faults.Hit(Boundary.BeforeLink);
        if (operation == "ownership") faults.Hit(Boundary.BeforeOwnership);
        var response = await base.SendAsync(request, token);
        if (!link) return response;
        try
        {
            LinkBodies.Enqueue(await response.Content.ReadAsStringAsync(token));
            faults.Hit(Boundary.AfterLink);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

internal sealed class CaptureLogs : ILoggerProvider
{
    public ConcurrentQueue<string> Entries { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Sink(Entries);
    public void Dispose() { }

    private sealed class Sink(ConcurrentQueue<string> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => entries.Enqueue($"{formatter(state, exception)} {exception}");
    }
}
