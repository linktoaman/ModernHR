using System.Text.Json.Serialization;
using HRConnect.Identity.Persistence;

namespace HRConnect.Identity.Ownership;

public sealed record EligibilityDecision(bool Allowed);
public sealed record OwnerDecision(bool Owned);
public sealed record OwnedCases(IReadOnlyList<Guid> CaseIds);
public sealed record CaseLink(Guid ReporterReference,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NamedLabel);

public sealed class CaseOwnership(IIdentityStore store)
{
    public async Task<EligibilityDecision> CheckEligibilityAsync(string employeeId, CancellationToken cancellationToken) =>
        await store.ForEligibleAccountAsync(employeeId,
            (_, _) => Task.FromResult<EligibilityDecision?>(new(true)), cancellationToken) ?? new(false);

    public async Task<OwnerDecision> CheckOwnerAsync(string employeeId, Guid caseId, CancellationToken cancellationToken) =>
        await store.ForEligibleAccountAsync<OwnerDecision>(employeeId, async (account, token) =>
            new(await account.OwnsAsync(caseId, token)), cancellationToken) ?? new(false);

    public Task<OwnedCases?> ListAsync(string employeeId, CancellationToken cancellationToken) =>
        store.ForEligibleAccountAsync<OwnedCases>(employeeId, async (account, token) =>
            new(await account.ListAsync(token)), cancellationToken);

    public Task<CaseLink?> LinkAsync(string employeeId, Guid caseId, bool namedSubmission, string? namedLabel,
        CancellationToken cancellationToken) =>
        caseId == Guid.Empty || (namedSubmission && string.IsNullOrWhiteSpace(namedLabel))
            ? Task.FromResult<CaseLink?>(null)
            : store.ForEligibleAccountAsync<CaseLink>(employeeId, async (account, token) =>
            {
                var reference = await account.LinkAsync(caseId, Guid.NewGuid(), namedSubmission, token);
                return reference is { } reporterReference
                    ? new CaseLink(reporterReference, namedSubmission ? namedLabel : null) : null;
            }, cancellationToken);
}
