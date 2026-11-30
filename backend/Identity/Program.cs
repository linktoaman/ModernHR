using System.Security.Claims;
using System.Text.Encodings.Web;
using HRConnect.Identity.Eligibility;
using HRConnect.Identity.Ownership;
using HRConnect.Identity.Persistence;
using HRConnect.Identity.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Npgsql;

IdentityHost.Build(args).Run();

public static class IdentityHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? registerApprovedAdapters = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Services.PostConfigure<LoggerFilterOptions>(options =>
        {
            options.Rules.Clear();
            options.MinLevel = LogLevel.None;
            options.Rules.Add(new LoggerFilterRule(null, typeof(EligibilityImportWorker).FullName, LogLevel.Warning, null));
        });
        builder.Services.Configure<LoggerFactoryOptions>(options => options.ActivityTrackingOptions = ActivityTrackingOptions.None);
        builder.Services.AddOptions<IdentityPilotOptions>().Bind(builder.Configuration.GetSection("Identity:Pilot"));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped(provider => ActivatorUtilities.CreateInstance<CorporateSession>(provider));
        builder.Services.AddScoped(provider => ActivatorUtilities.CreateInstance<CaseOwnership>(provider));
        builder.Services.AddScoped(provider => ActivatorUtilities.CreateInstance<EligibilityImport>(provider));
        builder.Services.AddHostedService<EligibilityImportWorker>();
        if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Identity")))
        {
            builder.Services.AddSingleton(provider => CreateDataSource(provider.GetRequiredService<IConfiguration>()));
            builder.Services.AddScoped<IIdentityStore, PostgresIdentityStore>();
        }
        builder.Services.AddAuthentication(ApprovedWorkloadHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApprovedWorkloadHandler>(ApprovedWorkloadHandler.SchemeName, null);
        builder.Services.AddAuthorization(options =>
        {
            var deny = new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build();
            options.DefaultPolicy = deny;
            options.FallbackPolicy = deny;
            options.AddPolicy("identity.workload", policy => policy
                .AddAuthenticationSchemes(ApprovedWorkloadHandler.SchemeName)
                .RequireAuthenticatedUser().RequireClaim("identity_scope", "identity.internal"));
            options.AddPolicy("identity.employee", policy => policy.RequireClaim("identity_scope", "identity.employee"));
            options.AddPolicy("identity.named-submission", policy =>
                policy.RequireClaim("identity_scope", "identity.named-submission"));
        });
        registerApprovedAdapters?.Invoke(builder);

        var app = builder.Build();
        app.UseExceptionHandler(errors => errors.Run(context => Results.StatusCode(503).ExecuteAsync(context)));
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            await next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/health/live", () => TypedResults.NoContent()).AllowAnonymous();
        app.MapGroup("/internal/v1").RequireAuthorization("identity.workload")
            .MapGet("/", () => TypedResults.NoContent());

        var employee = app.MapGroup("/internal/v1/identity").RequireAuthorization("identity.workload", "identity.employee");
        employee.MapPost("/eligibility", Task<IResult> (HttpContext context) => ExecuteAsync(context, false,
            async (ownership, session, token) => Results.Ok(await ownership.CheckEligibilityAsync(session.EmployeeId, token))));
        employee.MapPost("/ownership", (HttpContext context, CaseRequest request) => ExecuteAsync(context, false,
            async (ownership, session, token) => Results.Ok(await ownership.CheckOwnerAsync(session.EmployeeId, request.CaseId, token))));
        employee.MapPost("/owned-cases", Task<IResult> (HttpContext context) => ExecuteAsync(context, false,
            async (ownership, session, token) => ToResult(await ownership.ListAsync(session.EmployeeId, token))));
        employee.MapPost("/link", (HttpContext context, CaseRequest request) => LinkAsync(context, request, false));
        employee.MapPost("/link-named", (HttpContext context, CaseRequest request) => LinkAsync(context, request, true))
            .RequireAuthorization("identity.named-submission");
        return app;
    }

    private static Task<IResult> LinkAsync(HttpContext context, CaseRequest request, bool namedSubmission) =>
        ExecuteAsync(context, namedSubmission, async (ownership, session, token) =>
            ToResult(await ownership.LinkAsync(session.EmployeeId, request.CaseId, namedSubmission, session.NamedLabel, token)));

    private static async Task<IResult> ExecuteAsync(HttpContext context, bool namedSubmission,
        Func<CaseOwnership, ValidatedEmployeeSession, CancellationToken, Task<IResult>> operation)
    {
        var services = context.RequestServices;
        var options = services.GetRequiredService<IOptions<IdentityPilotOptions>>().Value;
        if (!IdentityPilot.IsReady(services, options))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!context.Request.Headers.TryGetValue("Identity-Employee-Assertion", out var assertions) || assertions.Count != 1)
        {
            return Results.Unauthorized();
        }

        var session = await services.GetRequiredService<CorporateSession>()
            .ResolveAsync(assertions.ToString(), context.User, namedSubmission, context.RequestAborted);
        return session is null ? Results.Unauthorized()
            : await operation(services.GetRequiredService<CaseOwnership>(), session, context.RequestAborted);
    }

    private static IResult ToResult<TResult>(TResult? result) where TResult : class => result is null
        ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);

    private static NpgsqlDataSource CreateDataSource(IConfiguration configuration)
    {
        var settings = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Identity"));
        settings.SslMode = SslMode.VerifyFull;
        settings.GssEncryptionMode = GssEncryptionMode.Disable;
        settings.IncludeErrorDetail = false;
        settings.LogParameters = false;
        return NpgsqlDataSource.Create(settings.ConnectionString);
    }

    private sealed record CaseRequest(Guid CaseId);
}

public interface IApprovedWorkloadValidator
{
    ValueTask<ClaimsPrincipal?> ValidateAsync(HttpContext context, CancellationToken cancellationToken);
}

internal sealed class ApprovedWorkloadHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApprovedWorkload";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var validator = Context.RequestServices.GetService<IApprovedWorkloadValidator>();
        var principal = validator is null ? null : await validator.ValidateAsync(Context, Context.RequestAborted);

        return principal?.Identity?.IsAuthenticated == true
            ? AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName))
            : AuthenticateResult.NoResult();
    }
}
