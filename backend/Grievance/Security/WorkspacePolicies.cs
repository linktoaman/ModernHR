using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace HRConnect.Grievance.Security;

public static class WorkspacePolicies
{
    public const string Employee = "workspace.employee";
    public const string Staff = "workspace.staff";
    public const string Oversight = "workspace.oversight";
    public const string Operator = "workspace.operator";

    public static IServiceCollection AddWorkspaceSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PilotConfiguration>().Bind(configuration.GetSection("Pilot"));
        services.AddAuthentication(CorporateSessionHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, CorporateSessionHandler>(CorporateSessionHandler.SchemeName, null);
        services.AddAuthorization(options =>
        {
            var deny = new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build();
            options.DefaultPolicy = deny;
            options.FallbackPolicy = deny;
            options.AddPolicy(Employee, policy => ConfigureWorkspace(policy, "employee"));
            options.AddPolicy(Staff, policy => ConfigureWorkspace(policy, "case_staff"));
            options.AddPolicy(Oversight, policy => ConfigureWorkspace(policy, "oversight"));
            options.AddPolicy(Operator, policy => policy.AddAuthenticationSchemes(CorporateSessionHandler.SchemeName)
                .RequireAuthenticatedUser().RequireRole("operator"));
        });
        return services;
    }

    private static void ConfigureWorkspace(AuthorizationPolicyBuilder policy, string role)
    {
        policy.AddAuthenticationSchemes(CorporateSessionHandler.SchemeName)
            .RequireAuthenticatedUser()
            .RequireRole(role)
            .RequireAssertion(context =>
            {
                if (context.User.IsInRole("operator") || context.Resource is not HttpContext request)
                {
                    return false;
                }

                var services = request.RequestServices;
                var pilot = services.GetRequiredService<IOptions<PilotConfiguration>>().Value;
                return pilot.AllowsAccess(services.GetService<IPilotIntegrationReadiness>())
                    && (role != "employee" || context.User.HasClaim("pilot_eligibility", "current"));
            });
    }
}

public sealed class PilotConfiguration
{
    public bool Enabled { get; init; }
    public int SchemaVersion { get; init; }
    public string? ReviewedRevision { get; init; }
    public string? Jurisdiction { get; init; }
    public string? AccessPrivacyEvidence { get; init; }
    public string? AccessibilityEvidence { get; init; }
    public string? RecoveryEvidence { get; init; }
    public string? OperationsEvidence { get; init; }
    public string? HrApproval { get; init; }
    public string? LegalApproval { get; init; }
    public string? PrivacyApproval { get; init; }
    public string? SecurityApproval { get; init; }

    public bool AllowsAccess(IPilotIntegrationReadiness? readiness) =>
        Enabled && SchemaVersion == 1
        && !string.IsNullOrWhiteSpace(ReviewedRevision) && !string.IsNullOrWhiteSpace(Jurisdiction)
        && !string.IsNullOrWhiteSpace(AccessPrivacyEvidence) && !string.IsNullOrWhiteSpace(AccessibilityEvidence)
        && !string.IsNullOrWhiteSpace(RecoveryEvidence) && !string.IsNullOrWhiteSpace(OperationsEvidence)
        && !string.IsNullOrWhiteSpace(HrApproval) && !string.IsNullOrWhiteSpace(LegalApproval)
        && !string.IsNullOrWhiteSpace(PrivacyApproval) && !string.IsNullOrWhiteSpace(SecurityApproval)
        && readiness?.IsReady(this) == true;
}

public interface IPilotIntegrationReadiness
{
    bool IsReady(PilotConfiguration configuration);
}

public interface ICorporateSessionValidator
{
    ValueTask<ClaimsPrincipal?> ValidateAsync(HttpContext context, CancellationToken cancellationToken);
}

internal sealed class CorporateSessionHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "CorporateSession";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var validator = Context.RequestServices.GetService<ICorporateSessionValidator>();
        var principal = validator is null ? null : await validator.ValidateAsync(Context, Context.RequestAborted);

        return principal?.Identity?.IsAuthenticated == true
            ? AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName))
            : AuthenticateResult.NoResult();
    }
}

public static class ApiErrors
{
    public static NotFound<ApiError> CaseUnavailable() => TypedResults.NotFound(new ApiError("case_not_found"));

    public static JsonHttpResult<ApiError> Unexpected() =>
        TypedResults.Json(new ApiError("unexpected_error"), statusCode: StatusCodes.Status500InternalServerError);
}

public sealed record ApiError(string Code);
