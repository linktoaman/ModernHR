using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace HRConnect.Identity.Sessions;

public interface IApprovedCorporateIam
{
    /// <summary>Validates the assertion and its delegation to the authenticated workload, and checks current IAM revocation and employee access. Returns null unless all checks succeed. Returns a named label only when requested for named submission.</summary>
    ValueTask<ValidatedEmployeeSession?> ValidateCurrentAsync(string assertion, ClaimsPrincipal workload,
        bool namedSubmission, CancellationToken cancellationToken);
}

public sealed record ValidatedEmployeeSession(string EmployeeId, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, string? NamedLabel = null);

public interface IApprovedIdentityPilot
{
    /// <summary>Confirms reviewed configuration, readiness evidence, and HR, Legal, Privacy and Security sign-offs for the designated pilot.</summary>
    bool IsReady();
}

public sealed class IdentityPilotOptions
{
    public bool Enabled { get; init; }
    public TimeSpan SessionMaximumAge { get; init; }
    public TimeSpan SnapshotMaximumAge { get; init; }
    public TimeSpan ImportInterval { get; init; }

    internal bool HasApprovedTiming => SessionMaximumAge > TimeSpan.Zero && ImportInterval >= TimeSpan.FromMilliseconds(1)
        && ImportInterval <= TimeSpan.FromMilliseconds(int.MaxValue) && ImportInterval < SnapshotMaximumAge;
}

internal static class IdentityPilot
{
    public static bool IsReady(IServiceProvider services, IdentityPilotOptions options) =>
        options.Enabled && options.HasApprovedTiming && services.GetService<IApprovedIdentityPilot>()?.IsReady() == true
        && services.GetService<IApprovedCorporateIam>() is not null
        && services.GetService<IApprovedWorkloadValidator>() is not null
        && services.GetService<Eligibility.IApprovedHrEligibilitySource>() is not null
        && services.GetService<Persistence.IIdentityStore>() is not null;
}

public sealed class CorporateSession(IApprovedCorporateIam iam, IOptions<IdentityPilotOptions> options, TimeProvider clock)
{
    public async ValueTask<ValidatedEmployeeSession?> ResolveAsync(string assertion, ClaimsPrincipal workload,
        bool namedSubmission, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(assertion) || workload.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var session = await iam.ValidateCurrentAsync(assertion, workload, namedSubmission, cancellationToken);
        var now = clock.GetUtcNow();
        return session is not null && IsValidEmployeeId(session.EmployeeId) && session.IssuedAt <= now
            && now < session.ExpiresAt && session.ExpiresAt - session.IssuedAt <= options.Value.SessionMaximumAge
            && (!namedSubmission || session.NamedLabel is { Length: <= 256 } label && !string.IsNullOrWhiteSpace(label))
            ? session : null;
    }

    internal static bool IsValidEmployeeId(string? value) => value is { Length: <= 256 }
        && !string.IsNullOrWhiteSpace(value) && value.AsSpan().Trim().Length == value.Length && !value.Any(char.IsControl);
}
