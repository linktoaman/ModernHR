using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Security;

GrievanceHost.Build(args).Run();

public static class GrievanceHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? registerApprovedAdapters = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders();
        builder.Services.AddWorkspaceSecurity(builder.Configuration);
        builder.Services.AddEmployeeIntake(builder.Configuration);
        registerApprovedAdapters?.Invoke(builder);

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
        var employee = api.MapGroup("/employee").RequireAuthorization(WorkspacePolicies.Employee);
        employee.MapGet("/", () => TypedResults.NoContent());
        employee.MapEmployeeIntake();
        api.MapGroup("/staff").RequireAuthorization(WorkspacePolicies.Staff)
            .MapGet("/", () => TypedResults.NoContent());
        api.MapGroup("/oversight").RequireAuthorization(WorkspacePolicies.Oversight)
            .MapGet("/", () => TypedResults.NoContent());
        return app;
    }
}
