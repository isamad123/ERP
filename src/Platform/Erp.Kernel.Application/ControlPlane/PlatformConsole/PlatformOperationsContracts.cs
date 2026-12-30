using System.Text.Json;

namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>One platform request as the console shows it (slice S1.17b): who asked, who decided, what it says; the payload holds no secret.</summary>
public sealed record PlatformRequestRow(
    Guid Id, string Kind, string Status, string? TenantCode, Guid? TargetUserId, string? TargetEmail, string Reason, JsonElement Payload,
    Guid RequestedBy, string RequestedByEmail, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt,
    Guid? DecidedBy, string? DecidedByEmail, DateTimeOffset? DecidedAt, string? DecisionNote,
    Guid? AppliedBy, string? AppliedByEmail, DateTimeOffset? AppliedAt, JsonElement? Result);

/// <summary>The outcome of a request action: done with the row, a refusal with its key, or not found.</summary>
public sealed record PlatformRequestResult(bool Done, string? Error = null, bool NotFound = false, PlatformRequestRow? Request = null)
{
    public static PlatformRequestResult Refused(string error) => new(false, error);

    public static readonly PlatformRequestResult Missing = new(false, NotFound: true);
}

/// <summary>
/// Requests held for a second platform user's approval (FR-ADM-PLT-03, -10, -11; slice S1.17b, rulings Q7 and Q8): an entitlement change,
/// suspend and resume, and the held user changes. Nobody decides their own request, nor one of a person whose account they created or
/// reset; a request ends after seven days. Every step is in the platform audit.
/// </summary>
public interface IPlatformRequests
{
    /// <summary><paramref name="view"/> is <c>open</c> (waiting or approved, default), <c>mine</c> (asked by the caller) or <c>all</c>.</summary>
    Task<IReadOnlyList<PlatformRequestRow>> ListAsync(PlatformCaller caller, string? view, string? tenantCode, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformRequestRow?> GetAsync(PlatformCaller caller, Guid id, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Asks to suspend or resume a customer (kinds <c>tenant_suspend</c> and <c>tenant_resume</c>), with a reason.</summary>
    Task<PlatformRequestResult> AskLifecycleAsync(PlatformCaller caller, string kind, string? tenantCode, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformRequestResult> ApproveAsync(PlatformCaller caller, Guid id, string? note, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformRequestResult> RejectAsync(PlatformCaller caller, Guid id, string? note, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Only the person who asked withdraws a request that is still waiting.</summary>
    Task<PlatformRequestResult> WithdrawAsync(PlatformCaller caller, Guid id, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Applies an approved entitlement change from the issuer's signed file (it must carry exactly the approved payload), or retries an approved request that stopped.</summary>
    Task<PlatformRequestResult> ApplyAsync(PlatformCaller caller, Guid id, string? signedEntitlementJson, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>One row of the customer list (FR-ADM-PLT-01). <c>Users</c> and <c>StorageBytes</c> are the latest usage readings; <c>Health</c> follows <c>CustomerHealth</c>.</summary>
public sealed record PlatformCustomerRow(
    string Code, string Name, string Status, string Region, string Cluster, string? Edition, IReadOnlyList<string> Modules, long? Users, long? StorageBytes,
    string LicenceState, string? Version, DateTimeOffset? LastActivity, string Health, bool LegalHold, DateTimeOffset? LastBackupAt);

public sealed record PlatformCustomerQuery(
    string? Search, string? Status, string? Region, string? Cluster, string? Edition, string? Module, string? LicenceState, string? Health,
    string? Sort, bool Descending, int Offset, int Limit);

public sealed record PlatformCustomerPage(IReadOnlyList<PlatformCustomerRow> Rows, int Total);

/// <summary>A customer with its domains, current entitlement and usage readings (no business data).</summary>
public sealed record PlatformCustomerDetail(
    PlatformCustomerRow Row, string DeploymentType, string CountryCode, string SizeProfile, IReadOnlyList<string> Domains, JsonElement? Entitlement,
    IReadOnlyDictionary<string, long> Usage, DateTimeOffset? LastRestoreTestAt, string? OpenRequest);

public sealed record PlatformEntitlementRow(int Version, string Edition, string Status, DateOnly EffectiveFrom, DateOnly? ExpiresAt, DateTimeOffset CreatedAt, string AppliedBy,
    IReadOnlyList<string> Modules, string? RequestedBy, string? ApprovedBy);

/// <summary>S1.74b (FR-ADM-PLT-04, R-1511): one issued licence file as the vendor recorded it. Never a key or a signature value.</summary>
public sealed record PlatformLicenceRow(string Customer, string Deployment, int Version, Guid? LicenceId, string Edition, string Status, DateOnly EffectiveFrom, DateOnly? ExpiresAt,
    string SigningKeyId, DateTimeOffset IssuedAt, bool Revoked, string? RevokedReason, DateTimeOffset? RevokedAt);

public sealed record PlatformBackupRow(DateTimeOffset At, string Action, string? By, string Outcome);

/// <summary>S1.74a-r1 (FR-KRN-TEN-06, R-1252): one move of a customer's database, with the source database it left for the operator.</summary>
public sealed record PlatformMoveRow(Guid Id, string FromCluster, string ToCluster, string FromRegion, string ToRegion, string FromDatabase, string Status, string? FailureCode,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? StartedBy);

public sealed record PlatformSavedView(Guid Id, string Name, JsonElement Filters);

/// <summary>The customer list, detail pages, export and saved views (FR-ADM-PLT-01; slice S1.17b). Reads the control plane only: never a customer's business data.</summary>
public interface IPlatformCustomers
{
    Task<PlatformCustomerPage> ListAsync(PlatformCaller caller, PlatformCustomerQuery query, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformCustomerDetail?> GetAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformEntitlementRow>> EntitlementsAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    /// <summary>The issued licences, newest first, optionally of one customer or one status (S1.74b, FR-ADM-PLT-04).</summary>
    Task<IReadOnlyList<PlatformLicenceRow>> LicencesAsync(PlatformCaller caller, string? customer, string? status, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformBackupRow>> BackupsAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    /// <summary>S1.74a-r1: the customer's moves between clusters or regions, newest first.</summary>
    Task<IReadOnlyList<PlatformMoveRow>> MovesAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    /// <summary>The list as CSV text (formulas neutralised), recorded in the platform audit (ruling Q10).</summary>
    Task<string> ExportCsvAsync(PlatformCaller caller, PlatformCustomerQuery query, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<IReadOnlyList<PlatformSavedView>> ViewsAsync(PlatformCaller caller, CancellationToken cancellationToken);

    /// <summary>Saves (or replaces by name) the person's filters; null when the name or filters are unusable.</summary>
    Task<PlatformSavedView?> SaveViewAsync(PlatformCaller caller, string? name, JsonElement filters, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<bool> DeleteViewAsync(PlatformCaller caller, Guid id, CancellationToken cancellationToken);
}

/// <summary>What the wizard asks to create a customer (FR-ADM-PLT-02): the details, cluster, domain, first administrator and the issuer's signed entitlement.</summary>
public sealed record PlatformProvisionRequest(
    string? Code, string? Name, string? LegalName, string? RegionCode, string? CountryCode, string? CurrencyCode, string? SizeProfile, string? Cluster,
    IReadOnlyList<string>? Hosts, string? AdminEmail, string? AdminName, string? SignedEntitlementJson, IReadOnlyList<string>? Packs);

public sealed record PlatformClusterRow(string Name, string Region, string Status, int Databases, int MaxDatabases);

public sealed record PlatformEditionDraft(string Edition, JsonElement Payload);

/// <summary>Progress of a background operation (provisioning or a backup): steps done, the running step, and on failure the step and its words.</summary>
/// <remarks>G31: <c>Places</c> names the tables and columns that stopped the masking of a test copy (at most 50), never a value.</remarks>
public sealed record PlatformOperationState(
    string Kind, string Code, string Status, IReadOnlyList<string> Steps, IReadOnlyList<string> Done, string? Current, string? FailedStep, string? Error,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt, JsonElement? Smoke, IReadOnlyList<string>? Places = null);

/// <summary>The smoke test after provisioning (ruling Q6): every domain resolves to the customer, its health answers, its sign-in page answers, the invitation is queued.</summary>
public sealed record PlatformSmokeCheck(string Name, bool Passed, string? Detail);

public sealed record PlatformSmokeResult(string Code, bool Passed, IReadOnlyList<PlatformSmokeCheck> Checks);

public sealed record PlatformOperationResult(bool Done, string? Error = null, IReadOnlyList<string>? Errors = null, PlatformOperationState? State = null, bool NotFound = false)
{
    public static PlatformOperationResult Refused(string error, IReadOnlyList<string>? errors = null) => new(false, error, errors);

    public static readonly PlatformOperationResult Missing = new(false, NotFound: true);
}

/// <summary>
/// Operations a platform user starts from the console and that take a while (FR-ADM-PLT-02, FR-ADM-PLT-11; slice S1.17b): creating a customer through the
/// provisioner (idempotent, resumable under its lock) and a backup now. They run in the host's background; progress is read here.
/// </summary>
public interface IPlatformOperations
{
    Task<IReadOnlyList<PlatformClusterRow>> ClustersAsync(PlatformCaller caller, CancellationToken cancellationToken);

    /// <summary>The edition templates written out for a customer code (to review, send to the issuer to sign, and upload in the last wizard step).</summary>
    Task<IReadOnlyList<PlatformEditionDraft>> EditionDraftsAsync(PlatformCaller caller, string? code, CancellationToken cancellationToken);

    /// <summary>Starts creating a customer (or resumes a failed run: the same call is the "retry"); answers at once, the run goes on in the background.</summary>
    Task<PlatformOperationResult> StartProvisioningAsync(PlatformCaller caller, PlatformProvisionRequest body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOperationState?> ProvisioningStateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    Task<PlatformSmokeResult?> SmokeTestAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOperationResult> StartBackupAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformOperationState?> BackupStateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken);

    /// <summary>Legal hold on or off (platform admin only, with a reason; ruling Q8).</summary>
    Task<PlatformOperationResult> SetLegalHoldAsync(PlatformCaller caller, string code, bool hold, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>What an entitlement change may change (FR-ADM-PLT-03, ruling Q7): any may be left out to keep the current value.</summary>
public sealed record PlatformEntitlementChange(
    string? Code, IReadOnlyList<string>? Modules, IReadOnlyDictionary<string, long>? Limits, DateOnly? ExpiresAt, bool ClearExpiry, DateOnly? MaintenanceExpiresAt, bool ClearMaintenance,
    IReadOnlyList<string>? Addons, string? Edition, DateOnly? EffectiveFrom, string? Reason);

/// <summary>The difference between the current entitlement and a drafted one: each line is a field, the current value and the new one.</summary>
public sealed record PlatformEntitlementDiffLine(string Field, string? Current, string? Proposed);

public sealed record PlatformEntitlementDraftResult(bool Done, string? Error = null, IReadOnlyList<string>? Errors = null, JsonElement? Payload = null,
    IReadOnlyList<PlatformEntitlementDiffLine>? Differences = null, PlatformRequestRow? Request = null);

/// <summary>Drafting an entitlement change for approval (FR-ADM-PLT-03): preview the difference, then ask; the signed file is applied through <see cref="IPlatformRequests.ApplyAsync"/>.</summary>
public interface IPlatformEntitlements
{
    Task<PlatformEntitlementDraftResult> PreviewAsync(PlatformCaller caller, PlatformEntitlementChange change, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformEntitlementDraftResult> AskAsync(PlatformCaller caller, PlatformEntitlementChange change, PlatformRequestInfo request, CancellationToken cancellationToken);
}
