namespace Erp.Kernel.Domain.ControlPlane;

/// <summary>Kinds of change a platform user asks for and another approves (slice S1.17b; the values of <c>cp.platform_requests.kind</c>).</summary>
public static class PlatformRequestKinds
{
    public const string UserCreate = "platform_user_create";
    public const string UserReset = "platform_user_reset";
    public const string UserRole = "platform_user_role";
    public const string EntitlementChange = "entitlement_change";
    public const string TenantSuspend = "tenant_suspend";
    public const string TenantResume = "tenant_resume";

    /// <summary>Starting a fleet run whose plan holds a production database (S1.63a, R-671).</summary>
    public const string FleetRun = "fleet_run";

    /// <summary>Putting a database into maintenance or taking it out by hand (S1.63a, R-676).</summary>
    public const string TenantMaintenance = "tenant_maintenance";

    /// <summary>Restoring a failed tenant's pre-migration backup (S1.63a, R-674).</summary>
    public const string FleetRollback = "fleet_rollback";

    /// <summary>Unblocking a push relay licence the platform blocked (S1.77a, R-770 ruling 3, R-778): a second platform admin decides.</summary>
    public const string PushRelayUnblock = "push_relay_unblock";

    /// <summary>
    /// Moving a customer's database to another cluster or region (S1.74a-r1, FR-KRN-TEN-06, R-1252): a second platform admin approves; the operator's
    /// <c>tenant move</c> then carries it out (backup, restore, verification, switch), so the approval itself changes nothing.
    /// </summary>
    public const string TenantMove = "tenant_move";

    /// <summary>
    /// Lowering a customer's licence clock marks to the real time after a forward clock jump (S1.74a2 review M5, R-1256 as amended): a second platform admin approves;
    /// <c>licence clock-reset</c> applies it within 24 hours of the approval.
    /// </summary>
    public const string LicenceClockReset = "licence_clock_reset";

    /// <summary>Closing a customer who leaves (G19, R-3372): the customer is locked and the waiting time begins; nothing is deleted.</summary>
    public const string TenantClose = "tenant_close";

    /// <summary>Deleting everything of a closed customer (G19, R-3372): the approval itself deletes nothing, a platform admin starts it afterwards.</summary>
    public const string TenantDelete = "tenant_delete";

    public static readonly IReadOnlyList<string> All = [UserCreate, UserReset, UserRole, EntitlementChange, TenantSuspend, TenantResume, FleetRun, TenantMaintenance, FleetRollback, PushRelayUnblock, TenantMove,
        LicenceClockReset, TenantClose, TenantDelete];
}

/// <summary>Statuses of a platform request (<c>cp.platform_requests.status</c>).</summary>
public static class PlatformRequestStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
    public const string Expired = "expired";
    public const string Applied = "applied";
    public const string Failed = "failed";
}

/// <summary>
/// Who may ask for and who may approve each kind of platform request (FR-ADM-PLT-03, -10, -11; slice S1.17b, rulings Q3 and Q7;
/// FR-XM-32 by analogy: nobody approves their own request). Pure rules; the service adds what only the audit knows
/// (whom the asker created or reset). A request lives seven days (ruling Q7).
/// </summary>
public static class PlatformRequestRules
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Kinds whose approval changes nothing by itself and is good only for a time after it (7 days, a licence clock reset less): an approval of these older than <see cref="Lifetime"/> is shown as expired
    /// (review G19, second look). The other kinds are carried out by their approval or wait for a file without an end.
    /// </summary>
    public static readonly IReadOnlyList<string> AgingApprovals = [PlatformRequestKinds.TenantMove, PlatformRequestKinds.TenantDelete, PlatformRequestKinds.LicenceClockReset];

    /// <summary>The status a person sees: a request nobody decided in time, and an approval nobody used in time, are expired.</summary>
    public static string ShownStatus(string kind, string status, DateTimeOffset expiresAt, DateTimeOffset? decidedAt, DateTimeOffset now) =>
        (status == PlatformRequestStatuses.Pending && now >= expiresAt) || (status == PlatformRequestStatuses.Approved && AgingApprovals.Contains(kind) && decidedAt <= now - Lifetime)
            ? PlatformRequestStatuses.Expired : status;

    /// <summary>
    /// Adding, resetting or giving the role of a <c>platform_admin</c> or <c>licensing</c> person waits for a second admin (S1.17a review
    /// finding 4, product owner's ruling 2026-12-01): these two roles reach every customer's entitlements and the platform's own users.
    /// </summary>
    public static bool IsHeldRole(string? role) => role is PlatformRoles.PlatformAdmin or PlatformRoles.Licensing;

    /// <summary>The permission needed to ask for a kind of request.</summary>
    public static string AskPermission(string kind) => kind switch
    {
        PlatformRequestKinds.UserCreate or PlatformRequestKinds.UserReset or PlatformRequestKinds.UserRole => PlatformPermissions.UsersManage,
        PlatformRequestKinds.EntitlementChange or PlatformRequestKinds.LicenceClockReset => PlatformPermissions.EntitlementsManage,
        PlatformRequestKinds.TenantSuspend or PlatformRequestKinds.TenantResume or PlatformRequestKinds.TenantMove
            or PlatformRequestKinds.TenantClose or PlatformRequestKinds.TenantDelete => PlatformPermissions.TenantsLifecycle,
        PlatformRequestKinds.FleetRun or PlatformRequestKinds.TenantMaintenance or PlatformRequestKinds.FleetRollback => PlatformPermissions.FleetRun,
        PlatformRequestKinds.PushRelayUnblock => PlatformPermissions.PushRelayManage,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown request kind."),
    };

    /// <summary>
    /// The roles that may approve a kind: people and lifecycle changes by a platform admin; an entitlement change by a licensing
    /// person or a platform admin (ruling Q7). The approver is never the asker (checked in <see cref="Refusal"/>).
    /// </summary>
    public static bool MayApprove(string kind, string? role) =>
        PlatformRoles.Allows(role, PlatformPermissions.Approve) && kind switch
        {
            PlatformRequestKinds.EntitlementChange => role is PlatformRoles.Licensing or PlatformRoles.PlatformAdmin,
            _ => role is PlatformRoles.PlatformAdmin,
        };

    /// <summary>
    /// The key of the refusal when <paramref name="approverId"/> may not decide a request, else null. <c>touchedByAsker</c> is true when the
    /// asker created, reset or re-linked the approver's account (read from the platform audit).
    /// </summary>
    public static string? Refusal(string kind, string status, Guid requestedBy, Guid? targetUserId, DateTimeOffset expiresAt, Guid approverId, string? approverRole, bool touchedByAsker, DateTimeOffset now)
    {
        if (status == PlatformRequestStatuses.Expired || (status == PlatformRequestStatuses.Pending && now >= expiresAt))
        {
            return PlatformRequestErrors.Expired;
        }

        if (status != PlatformRequestStatuses.Pending)
        {
            return PlatformRequestErrors.NotPending;
        }

        if (approverId == requestedBy || approverId == targetUserId)
        {
            return PlatformRequestErrors.OwnRequest;
        }

        if (!MayApprove(kind, approverRole))
        {
            return PlatformRequestErrors.MayNotApprove;
        }

        return touchedByAsker ? PlatformRequestErrors.AskerMadeApprover : null;
    }
}

/// <summary>Error keys of platform requests (texts in the console's lazy catalogues).</summary>
public static class PlatformRequestErrors
{
    public const string NotPending = "errors.platform.request_not_pending";
    public const string Expired = "errors.platform.request_expired";
    public const string OwnRequest = "errors.platform.request_own";
    public const string MayNotApprove = "errors.platform.request_may_not_approve";
    public const string AskerMadeApprover = "errors.platform.request_asker_made_approver";
    public const string AlreadyOpen = "errors.platform.request_already_open";
    public const string NotApproved = "errors.platform.request_not_approved";
}
