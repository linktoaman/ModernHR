using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddAuthentication(ApprovedWorkloadHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApprovedWorkloadHandler>(ApprovedWorkloadHandler.SchemeName, null);
builder.Services.AddAuthorization(options =>
{
    var deny = new AuthorizationPolicyBuilder().RequireAssertion(_ => false).Build();
    options.DefaultPolicy = deny;
    options.FallbackPolicy = deny;
    options.AddPolicy("identity.workload", policy => policy
        .AddAuthenticationSchemes(ApprovedWorkloadHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireClaim("identity_scope", "identity.internal"));
});

var app = builder.Build();
app.UseExceptionHandler(errors => errors.Run(context => Results.StatusCode(500).ExecuteAsync(context)));
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health/live", () => TypedResults.NoContent()).AllowAnonymous();
app.MapGroup("/internal/v1").RequireAuthorization("identity.workload")
    .MapGet("/", () => TypedResults.NoContent());

app.Run();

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
