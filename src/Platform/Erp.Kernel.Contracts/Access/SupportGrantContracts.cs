using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// Who a support-grant request acts as (slice S1.63b, Build item 10; FR-KRN-TEN-12): bound once per request by the support gate to the grant's read
/// permissions. The access engine then gives the request exactly those permissions, scope "all", salary and restricted fields hidden, never a user's roles.
/// </summary>
public sealed class SupportGrantContext
{
    public bool IsBound { get; private set; }

    public Guid GrantId { get; private set; }

    public string VendorName { get; private set; } = string.Empty;

    public DateTimeOffset ExpiresAt { get; private set; }

    public IReadOnlyList<string> Areas { get; private set; } = [];

    public IReadOnlySet<string> Permissions { get; private set; } = new HashSet<string>();

    public void Bind(Guid grantId, string vendorName, DateTimeOffset expiresAt, IReadOnlyList<string> areas, IEnumerable<string> permissions)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        if (IsBound)
        {
            throw new InvalidOperationException("The support grant of this request is already bound.");
        }

        IsBound = true;
        GrantId = grantId;
        VendorName = vendorName;
        ExpiresAt = expiresAt;
        Areas = areas;
        Permissions = permissions.ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>Codes of support grants shared by the gate, the services and the web (slice S1.63b).</summary>
public static class SupportGrantCodes
{
    /// <summary>The claim of a support token that names its grant (its <c>sub</c> is the grant id too: no user of the customer).</summary>
    public const string GrantClaim = "sg";

    /// <summary>The area of the kernel's read permissions (settings, organisation, roles, workflows, templates, numbering).</summary>
    public const string Configuration = "configuration";

    public const string ErrorEnded = "errors.iam.support_grant.ended";
    public const string ErrorReadOnly = "errors.iam.support_grant.read_only";
    public const string ErrorOutOfScope = "errors.iam.support_grant.out_of_scope";
    public const string ErrorOwnRequest = "errors.iam.support_grant.own_request";
    public const string ErrorState = "errors.iam.support_grant.state";
    public const string ErrorInstruction = "errors.iam.support_grant.instruction";

    public const string EventRequested = "iam.support_grant.requested";
    public const string EventApproved = "iam.support_grant.approved";
    public const string EventFirstUsed = "iam.support_grant.first_used";
    public const string EventExpiring = "iam.support_grant.expiring";

    public const string ReminderJob = "kernel.support_grant_reminders";
}

/// <summary>Permissions of the customer's support-access page (slice S1.63b): reading the grants and deciding them (approve, reject, revoke).</summary>
public static class SupportGrantPermissions
{
    public const string Read = "iam.support_grants.read";
    public const string Decide = "iam.support_grants.decide";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "iam", "permissions.iam.support_grants.read", true),
        new(Decide, "iam", "permissions.iam.support_grants.decide", true),
    ];
}

/// <summary>A support grant as the customer's administrators see it (the vendor's signed instruction is never answered).</summary>
public sealed record SupportGrantView(
    Guid Id, Guid GrantRef, string VendorName, IReadOnlyList<string> Areas, string Reason, int DurationMinutes, DateTimeOffset RequestedAt, string Status,
    Guid? DecidedBy, string? DecidedByName, DateTimeOffset? DecidedAt, string? DecisionNote, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt, bool InstructionVerified);

/// <summary>The answer of a decision: done, not found, or refused with a key.</summary>
public sealed record SupportGrantResult(bool Done, bool NotFound = false, string? Error = null, SupportGrantView? Grant = null);

/// <summary>The customer's side of support grants (slice S1.63b, FR-ADM-SEC-09): list, approve, reject, revoke. Nobody approves a grant they asked for.</summary>
public interface ISupportGrants
{
    Task<IReadOnlyList<SupportGrantView>> ListAsync(CancellationToken cancellationToken);

    Task<SupportGrantResult> ApproveAsync(Guid id, string? note, CancellationToken cancellationToken);

    Task<SupportGrantResult> RejectAsync(Guid id, string? note, CancellationToken cancellationToken);

    Task<SupportGrantResult> RevokeAsync(Guid id, string? note, CancellationToken cancellationToken);
}

/// <summary>A support grant as the gate found it in the control plane on this request (slice S1.63b).</summary>
public sealed record SupportGrantCheck(Guid GrantId, Guid PlatformUserId, string VendorName, IReadOnlyList<string> Areas, DateTimeOffset ExpiresAt);

/// <summary>What the support gate asks on every request under a grant (slice S1.63b): the grant now, its read permissions, and the record of each use.</summary>
public interface ISupportGrantRuntime
{
    Task<SupportGrantCheck?> CheckAsync(Guid grantId, CancellationToken cancellationToken);

    Task<IReadOnlySet<string>> PermissionsAsync(IReadOnlyList<string> areas, CancellationToken cancellationToken);

    Task RecordAsync(SupportGrantCheck grant, string method, string path, int status, CancellationToken cancellationToken);

    /// <summary>A request under a grant the control plane refuses (ended, revoked, unknown): recorded on both sides at most once a minute per grant (review M4).</summary>
    Task RecordRefusedAsync(Guid grantId, string method, string path, CancellationToken cancellationToken);
}

/// <summary>
/// The reviewed list of a module's read permissions a support grant may hold (slice S1.63b review H2 and M2, R-762): a grant holds only codes listed in
/// <see cref="Readable"/> (and not sensitive in the customer's catalogue); every other non-sensitive read of the module must be in <see cref="Excluded"/> with the
/// reason, so a new read permission is closed to support until somebody decides (test <c>…every_read_permission_is_decided_for_support</c>). Each module registers
/// one in the API host.
/// </summary>
public sealed record SupportReadable(string Module, IReadOnlyList<string> Readable, IReadOnlyDictionary<string, string> Excluded);
