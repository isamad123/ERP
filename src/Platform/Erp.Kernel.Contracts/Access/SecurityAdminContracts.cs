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

    /// <summary>S1.74b (FR-ADM-PLT-12, R-1514): on premises, download the diagnostic bundle for the vendor's support (no personal data, no values, no secrets).</summary>
    public const string DiagnosticsExport = "cfg.diagnostics.export";

    /// <summary>S1.74a2 (FR-ADM-SEC-04, R-1380): on premises, ask for and approve a rotation of the field key (a second person approves).</summary>
    public const string KeysRotate = "iam.keys.rotate";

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
        new(DiagnosticsExport, "cfg", "permissions.cfg.diagnostics.export", true),
        new(KeysRotate, "iam", "permissions.iam.keys.rotate", true),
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

    /// <summary>One person opened positions or evidence files of other people at least so many times on one day (X1, R-3332; FR-HRM-PRV-05). What counts is named by the modules (<see cref="EvidenceLooks"/>).</summary>
    public const string EvidenceAccess = "evidence_access";

    public static IReadOnlyList<string> All { get; } = [RepeatedFailures, NewAdmin, BulkExport, PermissionChange, LicenceChange, EvidenceAccess];

    /// <summary>The notification raised when a rule matches: one per rule and run, to the rule's people and the holders of its roles.</summary>
    public const string Event = "alert.security_rule";

    /// <summary>The notice to a rule's people, before and after, that an administrator changed or ended it (review S1.74a1 L6).</summary>
    public const string RuleChangedEvent = "alert.security_rule_changed";

    public const string Job = "kernel.security_alerts";
}

/// <summary>
/// The columns whose values a field-key rotation re-encrypts (S1.74a2, FR-ADM-SEC-04, R-1380): each <c>schema.table.column</c> holds field ciphertexts whose
/// purpose is that same name, in a table keyed by <c>id</c>. A module registers its own list in the hosts that run jobs. A column left out keeps its values
/// under the old key version (still readable); the rotation's report names it.
/// </summary>
public sealed record FieldKeyColumns(string Module, IReadOnlyList<string> Columns)
{
    /// <summary>
    /// Those of <see cref="Columns"/> whose table refuses a new value in every row (append-only evidence that may only be cleared). The rotation does not try them row by row: it counts them once, after
    /// every other column, so many such rows never keep it from the values it can seal again (review S1.81b L8, R-2158; additive).
    /// </summary>
    public IReadOnlyList<string> NeverChanged { get; init; } = [];
}

/// <summary>
/// What counts as a look at evidence for the alert kind <see cref="SecurityAlertKinds.EvidenceAccess"/> (X1, R-3332; FR-HRM-PRV-05): entries of the access log about <paramref name="Resources"/>
/// that showed one of <paramref name="Fields"/>, and openings of files whose owner type is one of <paramref name="FileOwnerTypes"/>. A module registers its own in the hosts that run jobs. A look at
/// somebody else's evidence is logged with its view scope (<c>ISensitiveAccessLog.RecordAsync</c> with <c>viewScope</c>), a look at one's own without: only the first counts. A file opened by whoever
/// uploaded it does not count, and neither does a look that showed nothing (a row count of 0).
/// </summary>
public sealed record EvidenceLooks(string Module, IReadOnlyList<string> Resources, IReadOnlyList<string> Fields, IReadOnlyList<string> FileOwnerTypes)
{
    /// <summary>Endings of the view scope of uses that show no person's evidence, counts only (additive).</summary>
    public IReadOnlyList<string> CountsOnly { get; init; } = [];
}

/// <summary>Names of the field-key rotation (S1.74a2, R-1380).</summary>
public static class FieldKeyRotationNames
{
    /// <summary>The held request: a tenant administrator asks, a second person with <see cref="SecurityAdminPermissions.KeysRotate"/> approves.</summary>
    public const string Kind = "iam.field_key.rotate";

    /// <summary>The job that prepares the new version, switches to it and re-encrypts the values in chunks (resumable, with progress).</summary>
    public const string Job = "kernel.field_key_rotation";

    /// <summary>Security events: asked, the new version in use, finished (with the counts).</summary>
    public const string Requested = "iam.field_key.rotation_requested";
    public const string Switched = "iam.field_key.rotation_switched";
    public const string Finished = "iam.field_key.rotation_finished";
}
