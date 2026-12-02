using System.Net;
using System.Security.Cryptography;
using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Security;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HRConnect.Grievance.Employee;

public interface IIntakeIdentityRequestAuthorizer
{
    ValueTask<bool> AuthorizeAsync(HttpContext context, HttpRequestMessage request, CancellationToken token);
}

public static class IntakeApi
{
    public static void AddEmployeeIntake(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(_ => new IntakeRules(configuration.GetSection("Intake:Policy").Get<IntakePolicy>() ?? new()));

        if (configuration.GetConnectionString("Grievance") is { Length: > 0 } database)
        {
            services.AddSingleton(_ => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(database)
            {
                SslMode = SslMode.VerifyFull,
                GssEncryptionMode = GssEncryptionMode.Disable,
                IncludeErrorDetail = false,
                LogParameters = false
            }.ConnectionString));
            services.AddScoped<ICaseStore, PostgresCaseStore>();
        }

        if (Uri.TryCreate(configuration["Intake:IdentityOrigin"], UriKind.Absolute, out var origin)
            && origin.Scheme == Uri.UriSchemeHttps && origin.AbsolutePath == "/"
            && origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0)
        {
            services.AddHttpClient(IdentityCaseClient.ClientName, client => client.BaseAddress = origin)
                .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    ActivityHeadersPropagator = null
                });
            services.AddScoped<IEmployeeCaseIdentity, IdentityCaseClient>();
        }
        services.AddSingleton(_ => new RetryKey(configuration["Intake:RetrySecret"]));
    }

    public static void MapEmployeeIntake(this RouteGroupBuilder employee)
    {
        employee.MapGet("/intake", Task<IResult> (HttpContext context) => WithRuntimeAsync(context, async (rules, identity, _) =>
            await identity.IsEligibleAsync(context, context.RequestAborted)
                ? Results.Ok(rules.Form) : Error("eligibility_required", 403)));

        employee.MapPost("/cases", (HttpContext context, IntakeSubmission input) =>
            WithRuntimeAsync(context, async (_, _, creation) =>
            {
                var result = await creation.SubmitAsync(context, input, context.RequestAborted);
                if (result.Receipt is { } receipt)
                {
                    return Results.Created($"/api/v1/employee/cases/{receipt.CaseId:D}", receipt);
                }
                return Results.Json(result.Error, statusCode: result.Error!.Code switch
                {
                    "validation_failed" => 400,
                    "eligibility_required" => 403,
                    "policy_review_required" or "retry_conflict" => 409,
                    _ => 503
                });
            }));

        employee.MapGet("/cases", Task<IResult> (HttpContext context) => WithTrackerAsync(context, async (tracker, _) =>
            await tracker.ListAsync(context, context.RequestAborted) is { } cases
                ? Results.Ok(cases) : Error("eligibility_required", 403)));

        employee.MapGet("/cases/{caseId:guid}", (HttpContext context, Guid caseId) =>
            WithTrackerAsync(context, async (tracker, _) =>
                await tracker.ReadAsync(context, caseId, context.RequestAborted) is { } item
                    ? Results.Ok(item) : ApiErrors.CaseUnavailable()));

        employee.MapPost("/cases/{caseId:guid}/messages", (HttpContext context, Guid caseId, EmployeeMessageRequest request) =>
            WithTrackerAsync(context, (tracker, store) => store is PostgresCaseStore messages
                ? messages.SendEmployeeMessageAsync(caseId, CaseMessages.Parse(request.Text, request.RetryToken),
                    token => tracker.OwnsAsync(context, caseId, token), context.RequestAborted)
                : Task.FromResult(Error("intake_unavailable", 503))));
    }

    private static Task<IResult> WithTrackerAsync(HttpContext context,
        Func<TrackerProjection, ICaseStore, Task<IResult>> operation) =>
        WithRuntimeAsync(context, (_, identity, store, _) => operation(new(store, identity), store));

    private static Task<IResult> WithRuntimeAsync(HttpContext context,
        Func<IntakeRules, IEmployeeCaseIdentity, CaseCreation, Task<IResult>> operation) =>
        WithRuntimeAsync(context, (rules, identity, store, secret) => operation(rules, identity,
            new(store, identity, rules, secret, context.RequestServices.GetRequiredService<TimeProvider>())));

    private static async Task<IResult> WithRuntimeAsync(HttpContext context,
        Func<IntakeRules, IEmployeeCaseIdentity, ICaseStore, byte[], Task<IResult>> operation)
    {
        var services = context.RequestServices;
        var rules = services.GetRequiredService<IntakeRules>();
        var pilot = services.GetRequiredService<IOptions<PilotConfiguration>>().Value;
        if (!rules.IsEffective(pilot) || services.GetRequiredService<RetryKey>().Value is not { } secret
            || services.GetService<IIntakeIdentityRequestAuthorizer>() is null
            || services.GetService<ICaseStore>() is not { } store
            || services.GetService<IEmployeeCaseIdentity>() is not { } identity)
        {
            return Error("intake_unavailable", 503);
        }

        try
        {
            return await operation(rules, identity, store, secret);
        }
        catch (Exception exception) when (exception is NpgsqlException or HttpRequestException
            or System.Text.Json.JsonException or TimeoutException or WorkflowPolicyUnavailableException
            || (exception is OperationCanceledException && !context.RequestAborted.IsCancellationRequested))
        {
            return Error("intake_unavailable", 503);
        }
    }

    private static IResult Error(string code, int status) => Results.Json(new ApiError(code), statusCode: status);

    private sealed class RetryKey(string? encoded)
    {
        public byte[]? Value { get; } = Decode(encoded);

        private static byte[]? Decode(string? value)
        {
            Span<byte> buffer = stackalloc byte[32];
            return value is not null && Convert.TryFromBase64String(value, buffer, out var written)
                && written == buffer.Length ? buffer.ToArray() : null;
        }
    }
}

internal sealed class IdentityCaseClient(IHttpClientFactory factory, IIntakeIdentityRequestAuthorizer authorizer)
    : IEmployeeCaseIdentity
{
    public const string ClientName = "grievance-intake-identity";

    public async Task<bool> IsEligibleAsync(HttpContext context, CancellationToken token) =>
        (await SendAsync<Eligibility>(context, "eligibility", null, token))?.Allowed == true;

    public async Task<bool> OwnsAsync(HttpContext context, Guid caseId, CancellationToken token) =>
        (await SendAsync<Ownership>(context, "ownership", caseId, token))?.Owned == true;

    public async Task<Guid[]?> ListOwnedAsync(HttpContext context, CancellationToken token) =>
        (await SendAsync<OwnedCases>(context, "owned-cases", null, token))?.CaseIds;

    public Task<ReporterLink?> LinkAsync(HttpContext context, Guid caseId, bool named, CancellationToken token) =>
        SendAsync<ReporterLink>(context, named ? "link-named" : "link", caseId, token);

    private async Task<T?> SendAsync<T>(HttpContext context, string operation, Guid? caseId, CancellationToken token)
        where T : class
    {
        using var client = factory.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress!, $"internal/v1/identity/{operation}"));
        if (caseId is { } reference)
        {
            request.Content = JsonContent.Create(new { caseId = reference });
        }
        if (!await authorizer.AuthorizeAsync(context, request, token))
        {
            return null;
        }
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return null;
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(token);
    }

    private sealed record Eligibility(bool Allowed);
    private sealed record Ownership(bool Owned);
    private sealed record OwnedCases(Guid[] CaseIds);
}
