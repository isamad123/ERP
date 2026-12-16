using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// Permissions of the security administration of slice S1.74a (CR-164): the security dashboard (FR-ADM-SEC-01), alert rules (FR-ADM-SEC-03), the keys page
/// (FR-ADM-SEC-04), the effective-access viewer (FR-ADM-ROL-05), administrators' field classes (FR-ADM-SEC-05) and the customer's licence upload (FR-KRN-ENT-08).
/// The baseline Tenant Admin holds them through its <c>iam.*</c> and <c>cfg.*</c> patterns.
/// </summary>
public static class SecurityAdminPermissions
{
    public const string DashboardRead = "iam.security_dashboard.read";
    public const string AlertsRead = "iam.security_alerts.read";
    public const string AlertsManage = "iam.security_alerts.manage";
    public const string KeysRead = "iam.keys.read";
    public const string AccessExplain = "iam.access.explain";
    public const string ClassificationsRead = "cfg.field_classifications.read";
    public const string ClassificationsManage = "cfg.field_classifications.manage";
    public const string LicenceUpload = "cfg.licence.upload";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(DashboardRead, "iam", "permissions.iam.security_dashboard.read", true),
        new(AlertsRead, "iam", "permissions.iam.security_alerts.read", true),
        new(AlertsManage, "iam", "permissions.iam.security_alerts.manage", true),
        new(KeysRead, "iam", "permissions.iam.keys.read", true),
        new(AccessExplain, "iam", "permissions.iam.access.explain", true),
        new(ClassificationsRead, "cfg", "permissions.cfg.field_classifications.read", false),
        new(ClassificationsManage, "cfg", "permissions.cfg.field_classifications.manage", true),
        new(LicenceUpload, "cfg", "permissions.cfg.licence.upload", true),
    ];
}

/// <summary>The closed list of security alert rule kinds (FR-ADM-SEC-03; slice S1.74a, R-1264).</summary>
public static class SecurityAlertKinds
{
    public const string RepeatedFailures = "repeated_failures";
    public const string NewAdmin = "new_admin";
    public const string BulkExport = "bulk_export";
    public const string PermissionChange = "permission_change";
    public const string LicenceChange = "licence_change";

    public static IReadOnlyList<string> All { get; } = [RepeatedFailures, NewAdmin, BulkExport, PermissionChange, LicenceChange];

    /// <summary>The notification raised when a rule matches: one per rule and run, to the rule's people and the holders of its roles.</summary>
    public const string Event = "alert.security_rule";

    /// <summary>The notice to a rule's people, before and after, that an administrator changed or ended it (review S1.74a1 L6).</summary>
    public const string RuleChangedEvent = "alert.security_rule_changed";

    public const string Job = "kernel.security_alerts";
}
