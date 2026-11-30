using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HRConnect.Grievance.Employee;
using HRConnect.Grievance.Persistence;

namespace HRConnect.Grievance.Cases;

public sealed record EmployeeCase(Guid CaseId, string CategoryId, string Status, string Mode,
    DateTimeOffset SubmittedAt, string Guidance);
public sealed record ReporterLink(Guid ReporterReference, string? NamedLabel);
public sealed record SubmissionError(string Code, Dictionary<string, string[]>? Fields = null);
public sealed record SubmissionResult(EmployeeCase? Receipt, SubmissionError? Error)
{
    public static SubmissionResult Reject(string code, Dictionary<string, string[]>? fields = null) =>
        new(null, new(code, fields));
}

public interface IEmployeeCaseIdentity
{
    Task<bool> IsEligibleAsync(HttpContext context, CancellationToken token);
    Task<bool> OwnsAsync(HttpContext context, Guid caseId, CancellationToken token);
    Task<Guid[]?> ListOwnedAsync(HttpContext context, CancellationToken token);
    Task<ReporterLink?> LinkAsync(HttpContext context, Guid caseId, bool named, CancellationToken token);
}

public sealed class CaseCreation(ICaseStore store, IEmployeeCaseIdentity identity, IntakeRules rules,
    byte[] retrySecret, TimeProvider clock)
{
    public async Task<SubmissionResult> SubmitAsync(HttpContext context, IntakeSubmission input, CancellationToken token)
    {
        if (context.User.Identity is not ClaimsIdentity { IsAuthenticated: true } session
            || !Guid.TryParse(session.FindFirst(EvidenceDelivery.GrievanceActorReferenceClaim)?.Value, out var actor)
            || actor == Guid.Empty || !await identity.IsEligibleAsync(context, token))
        {
            return SubmissionResult.Reject("eligibility_required");
        }
        if (input.RetryToken is not { Length: >= 16 and <= 128 } retryToken
            || !retryToken.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
        {
            return SubmissionResult.Reject("validation_failed", new() { ["retryToken"] = ["invalid"] });
        }

        var key = Digest($"retry:{actor:D}:{retryToken}");
        var fingerprint = Digest(JsonSerializer.Serialize(new
        {
            input.PolicyVersion, input.Mode, input.CategoryId,
            Answers = input.Answers?.OrderBy(answer => answer.Key, StringComparer.Ordinal)
                .Select(answer => new { answer.Key, answer.Value }).ToArray() ?? []
        }));

        var staged = await store.FindRetryAsync(key, token);
        if (staged is null)
        {
            if (input.PolicyVersion != rules.Form.PolicyVersion)
            {
                return SubmissionResult.Reject("policy_review_required");
            }
            var decision = rules.Evaluate(input, out var errors);
            if (decision is null)
            {
                return SubmissionResult.Reject("validation_failed", errors);
            }

            staged = await store.StageAsync(key, fingerprint, Guid.NewGuid(), clock.GetUtcNow(),
                rules.Form.PolicyVersion, rules.PolicyStamp, decision, rules.InitialStatus, rules.Guidance, token);
        }

        if (!CryptographicOperations.FixedTimeEquals(staged.Fingerprint, fingerprint))
        {
            return SubmissionResult.Reject("retry_conflict");
        }

        if (!staged.Committed)
        {
            if (staged.PolicyStamp != rules.PolicyStamp)
            {
                return SubmissionResult.Reject("policy_review_required");
            }
            var link = await identity.LinkAsync(context, staged.CaseId, staged.Named, token);
            if (link is null || link.ReporterReference == Guid.Empty
                || (staged.Named && string.IsNullOrWhiteSpace(link.NamedLabel))
                || !await identity.OwnsAsync(context, staged.CaseId, token))
            {
                return SubmissionResult.Reject("submission_pending");
            }
            await store.ActivateAsync(staged.CaseId, link with { NamedLabel = staged.Named ? link.NamedLabel : null }, token);
        }

        var receipt = await ReadAsync(context, staged.CaseId, token);
        return receipt is null ? SubmissionResult.Reject("submission_pending") : new(receipt, null);
    }

    public async Task<EmployeeCase?> ReadAsync(HttpContext context, Guid caseId, CancellationToken token) =>
        await identity.OwnsAsync(context, caseId, token) ? await store.ReadAsync(caseId, token) : null;

    public async Task<IReadOnlyList<EmployeeCase>?> ListAsync(HttpContext context, CancellationToken token)
    {
        var owned = await identity.ListOwnedAsync(context, token);
        return owned is null ? null : await store.ListAsync(owned, token);
    }

    private byte[] Digest(string value) => HMACSHA256.HashData(retrySecret, Encoding.UTF8.GetBytes(value));
}
