using HRConnect.Grievance.Cases;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Oversight;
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
        builder.Services.AddStaffQueues(builder.Configuration);
        builder.Services.AddOversightSnapshots(builder.Configuration);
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
        var staff = api.MapGroup("/staff").RequireAuthorization(WorkspacePolicies.Staff);
        staff.MapGet("/", () => TypedResults.NoContent());
        staff.MapStaffQueues();
        var oversight = api.MapGroup("/oversight").RequireAuthorization(WorkspacePolicies.Oversight);
        oversight.MapGet("/", () => TypedResults.NoContent());
        oversight.MapOversightSnapshots();
        return app;
    }
}
