using HRConnect.Grievance.Security;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddWorkspaceSecurity(builder.Configuration);

var app = builder.Build();
app.UseExceptionHandler(errors => errors.Run(context => ApiErrors.Unexpected().ExecuteAsync(context)));
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health/live", () => TypedResults.NoContent()).AllowAnonymous();

var api = app.MapGroup("/api/v1");
api.MapGroup("/employee").RequireAuthorization(WorkspacePolicies.Employee)
    .MapGet("/", () => TypedResults.NoContent());
api.MapGroup("/staff").RequireAuthorization(WorkspacePolicies.Staff)
    .MapGet("/", () => TypedResults.NoContent());
api.MapGroup("/oversight").RequireAuthorization(WorkspacePolicies.Oversight)
    .MapGet("/", () => TypedResults.NoContent());

app.Run();
