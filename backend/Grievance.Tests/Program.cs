using System.Security.Claims;
using HRConnect.Grievance.Persistence;
using HRConnect.Grievance.Security;

PilotRequiresConfigurationAndIntegration();
await CopiedEvidenceReferenceDoesNotBypassAccessAsync();
await EvidenceDeliveryFailsClosedWhenAuditFailsAsync();
await IntakeTests.ValidationLeavesNoCaseAsync();
await IntakeTests.InterruptedConflictSubmissionResumesAsync();
await IntakeTests.TrackerRequiresCurrentOwnerAsync();
CaseMessagesTests.LabelsRespectReportingModeAndPermission();
CaseMessagesTests.RejectInvalidCommandsAndConflictingRetries();
StaffAccessTests.UnassignedFallbackAndAssignmentRequireCurrentScope();
StaffAccessTests.ConflictTransferRevokesFormerScope();
await StaffAccessTests.CaseDetailUsesScopedControlsAsync();
WorkflowTests.DeadlinesFollowVersionedRules();
WorkflowTests.ClosureProducesAnAtomicChangeAndBlocksSend();
await ReportingTests.StagesOnlyApprovedMilestoneCountsAsync();
ReportingTests.AppliesApprovedMeasurementRules();
StaffLifecycleTests.OversightProjection();
StaffLifecycleTests.OversightKpiPopulation();
await SnapshotTests.WithholdsUncheckedSetsAsync();
await SnapshotTests.ReadsOnlyPublishedViewsAsync();
await EvidenceTests.FailedUploadsPreserveExistingRecordsAsync();
await EvidenceTests.SameDownloadPathRechecksTransferredScopeAsync();
StaffLifecycleTests.ConflictAndClosurePolicy();
await StaffLifecycleTests.RunAsync();

/// <summary>3cb8b2bb37814f13b94bd422f10d71c5 / TASK-001 / AC-002: activation requires a complete reviewed configuration and ready integrations.</summary>
static void PilotRequiresConfigurationAndIntegration()
{
    var reviewed = new PilotConfiguration
    {
        Enabled = true,
        SchemaVersion = 1,
        ReviewedRevision = "reviewed-test-revision",
        Jurisdiction = "test-jurisdiction",
        AccessPrivacyEvidence = "access-privacy-test",
        AccessibilityEvidence = "accessibility-test",
        RecoveryEvidence = "recovery-test",
        OperationsEvidence = "operations-test",
        HrApproval = "hr-test",
        LegalApproval = "legal-test",
        PrivacyApproval = "privacy-test",
        SecurityApproval = "security-test"
    };

    Assert(!new PilotConfiguration().AllowsAccess(new TestReadiness(true)), "Defaults must deny access.");
    Assert(!new PilotConfiguration { Enabled = true, SchemaVersion = 1 }.AllowsAccess(new TestReadiness(true)),
        "An enable flag cannot substitute for reviewed configuration.");
    Assert(!reviewed.AllowsAccess(null), "An absent integration cannot enable the pilot.");
    Assert(!reviewed.AllowsAccess(new TestReadiness(false)), "An unready integration cannot enable the pilot.");
    Assert(reviewed.AllowsAccess(new TestReadiness(true)), "A complete reviewed configuration can pass readiness.");
}

/// <summary>3cb8b2bb37814f13b94bd422f10d71c5 / TASK-001 / AC-001: a copied evidence reference cannot read the private store without a current grant.</summary>
static async Task CopiedEvidenceReferenceDoesNotBypassAccessAsync()
{
    var actorReference = Guid.NewGuid();
    var actor = CreateEvidenceActor(actorReference);
    var reference = new CaseEvidenceReference(Guid.NewGuid(), Guid.NewGuid());
    var access = new TestEvidenceAccess { Allowed = true };
    var store = new TestEvidenceStore();
    var audit = new TestRestrictedAudit();
    var delivery = new EvidenceDelivery(access, store, audit);

    await using var authorized = await delivery.OpenAsync(actor, reference, CancellationToken.None);
    Assert(authorized is not null && store.Reads == 1, "Authorized delivery reads the private store.");
    Assert(audit.Entries is [{ Result: AuditResult.Allowed }], "Successful delivery is audited before returning.");

    access.Allowed = false;
    var denied = await delivery.OpenAsync(actor, reference, CancellationToken.None);
    Assert(denied is null && store.Reads == 1, "Replaying a reference after revocation must not reach storage.");

    access.Allowed = true;
    store.Exists = false;
    var unknown = await delivery.OpenAsync(actor, reference, CancellationToken.None);
    Assert(unknown is null && unknown == denied, "Unknown and denied references have the same outward result.");
    Assert(audit.Entries is [{ Result: AuditResult.Allowed }, { Result: AuditResult.Denied }, { Result: AuditResult.NotFound }],
        "Denied and unknown retrievals are distinguished only in restricted audit.");
    Assert(audit.Entries.All(entry => entry.ActorReference == actorReference && entry.Action == AuditAction.EvidenceRead
        && entry.ResourceReference == (entry.Result == AuditResult.Allowed ? reference.EvidenceId : null)),
        "Audit records use only grievance-local references and omit unverified targets.");
}

static async Task EvidenceDeliveryFailsClosedWhenAuditFailsAsync()
{
    var actor = CreateEvidenceActor(Guid.NewGuid());
    var reference = new CaseEvidenceReference(Guid.NewGuid(), Guid.NewGuid());
    var store = new TestEvidenceStore();
    var auditFailure = new InvalidOperationException("Audit unavailable.");
    var delivery = new EvidenceDelivery(new TestEvidenceAccess { Allowed = true }, store,
        new TestRestrictedAudit { Failure = auditFailure });

    try
    {
        await using var stream = await delivery.OpenAsync(actor, reference, CancellationToken.None);
    }
    catch (InvalidOperationException exception) when (ReferenceEquals(exception, auditFailure))
    {
        Assert(store.LastOpened is { CanRead: false }, "An unaudited stream must be disposed, not delivered.");
        return;
    }

    throw new InvalidOperationException("Evidence delivery must fail when restricted audit cannot append.");
}

static ClaimsPrincipal CreateEvidenceActor(Guid actorReference) => new(new ClaimsIdentity(
    [new Claim(EvidenceDelivery.GrievanceActorReferenceClaim, actorReference.ToString())], "test-session"));

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed class TestReadiness(bool ready) : IPilotIntegrationReadiness
{
    public bool IsReady(PilotConfiguration configuration) => ready;
}

sealed class TestEvidenceAccess : ICaseEvidenceAccess
{
    public bool Allowed { get; set; }

    public ValueTask<bool> CanReadAsync(
        ClaimsPrincipal actor, CaseEvidenceReference reference, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Allowed);
}

sealed class TestEvidenceStore : IPrivateEvidenceStore
{
    public bool Exists { get; set; } = true;
    public int Reads { get; private set; }
    public Stream? LastOpened { get; private set; }

    public ValueTask<Stream?> OpenReadAsync(CaseEvidenceReference reference, CancellationToken cancellationToken)
    {
        Reads++;
        LastOpened = Exists ? new MemoryStream() : null;
        return ValueTask.FromResult(LastOpened);
    }
}

sealed class TestRestrictedAudit : IRestrictedAudit
{
    public List<RestrictedAuditEvent> Entries { get; } = [];
    public Exception? Failure { get; init; }

    public ValueTask AppendAsync(RestrictedAuditEvent entry, CancellationToken cancellationToken)
    {
        if (Failure is not null)
        {
            return ValueTask.FromException(Failure);
        }

        Entries.Add(entry);
        return ValueTask.CompletedTask;
    }
}
