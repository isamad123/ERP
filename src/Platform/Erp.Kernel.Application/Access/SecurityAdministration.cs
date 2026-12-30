using Erp.Kernel.Contracts.Access;

namespace Erp.Kernel.Application.Access;

/// <summary>One security alert rule as the rules page shows it (FR-ADM-SEC-03; slice S1.74a). <see cref="Reaches"/> (S1.98, R-3030): how many active people it tells today, by the job's own rule; null for an ended rule.</summary>
public sealed record SecurityAlertRuleView(
    Guid Id,
    string Code,
    string Name,
    string Kind,
    int? Threshold,
    int? WindowMinutes,
    IReadOnlyList<Guid> RecipientUserIds,
    IReadOnlyList<string> RecipientRoleCodes,
    bool Active,
    DateTimeOffset? EndedAt,
    DateTimeOffset? CheckedUntil,
    long RowVersion,
    int? Reaches = null);

/// <summary>A new rule, or the new values of a rule (its code and kind never change: end it and add another).</summary>
public sealed record SecurityAlertRuleRequest(
    string? Code,
    string? Name,
    string? Kind,
    int? Threshold,
    int? WindowMinutes,
    IReadOnlyList<Guid>? RecipientUserIds,
    IReadOnlyList<string>? RecipientRoleCodes,
    bool? Active,
    long? RowVersion);

/// <summary>The customer's security alert rules (FR-ADM-SEC-03): read with <see cref="SecurityAdminPermissions.AlertsRead"/>, changed with <see cref="SecurityAdminPermissions.AlertsManage"/>.</summary>
public interface ISecurityAlertRules
{
    /// <summary>Every rule, ended ones last; null when the caller may not read them.</summary>
    Task<IReadOnlyList<SecurityAlertRuleView>?> ListAsync(CancellationToken cancellationToken);

    Task<AccessResult> AddAsync(SecurityAlertRuleRequest request, CancellationToken cancellationToken);

    Task<AccessResult> ChangeAsync(Guid id, SecurityAlertRuleRequest request, CancellationToken cancellationToken);

    Task<AccessResult> EndAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>
/// The pure checks of a security alert rule (slice S1.74a, R-1264): the kind is one of the closed list; <c>repeated_failures</c> names a count (2 to 1,000) and a window
/// (1 to 1,440 minutes); <c>bulk_export</c> names a row count (1 to 50,000; an export with a sensitive class always counts); <c>evidence_access</c> names how many looks of one
/// person on one day (1 to 50,000; X1, R-3332); the other kinds take neither; a rule tells
/// at least one person or role and at most 50 of each. Returns the message key of the first problem, or null.
/// </summary>
public static class SecurityAlertRuleChecks
{
    public const int MaxRecipients = 50;

    public static string? Problem(string? code, string? name, string? kind, int? threshold, int? window, IReadOnlyList<Guid>? users, IReadOnlyList<string>? roles)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length > 40 || code != code.Trim())
        {
            return "errors.security_alerts.code_invalid";
        }

        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 200)
        {
            return "errors.security_alerts.name_invalid";
        }

        if (kind is null || !SecurityAlertKinds.All.Contains(kind))
        {
            return "errors.security_alerts.kind_invalid";
        }

        var thresholdOk = kind switch
        {
            SecurityAlertKinds.RepeatedFailures => threshold is >= 2 and <= 1000 && window is >= 1 and <= 1440,
            SecurityAlertKinds.BulkExport or SecurityAlertKinds.EvidenceAccess => threshold is >= 1 and <= 50000 && window is null,
            _ => threshold is null && window is null,
        };
        if (!thresholdOk)
        {
            return "errors.security_alerts.threshold_invalid";
        }

        var userCount = users?.Count ?? 0;
        var roleCount = roles?.Count ?? 0;
        if (userCount + roleCount == 0 || userCount > MaxRecipients || roleCount > MaxRecipients
            || (users?.Distinct().Count() ?? 0) != userCount || (roles?.Distinct(StringComparer.Ordinal).Count() ?? 0) != roleCount
            || (roles?.Any(string.IsNullOrWhiteSpace) ?? false))
        {
            return "errors.security_alerts.recipients_invalid";
        }

        return null;
    }

    /// <summary>
    /// Repeated failures: given one subject's failure times in ascending order, the times at which the count within the window reaches the threshold
    /// exactly (one alert per crossing, never one per failure after it). Only times after <paramref name="after"/> are reported.
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> Crossings(IReadOnlyList<DateTimeOffset> times, int threshold, TimeSpan window, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(times);
        var crossings = new List<DateTimeOffset>();
        var start = 0;
        for (var i = 0; i < times.Count; i++)
        {
            while (times[i] - times[start] >= window)
            {
                start++;
            }

            if (i - start + 1 == threshold && times[i] > after)
            {
                crossings.Add(times[i]);
            }
        }

        return crossings;
    }
}

/// <summary>A count over the last day and the last seven days.</summary>
public sealed record SecurityCount(long LastDay, long LastWeek);

/// <summary>Multi-factor coverage of the active users, and of the privileged ones (holding a sensitive permission).</summary>
public sealed record MfaCoverage(long ActiveUsers, long WithMfa, long PrivilegedUsers, long PrivilegedWithoutMfa);

/// <summary>The licence as the dashboard shows it.</summary>
public sealed record LicenceTile(string State, DateOnly? ExpiresOn, DateOnly? NextChange, string? NextState);

/// <summary>One recent security event (shown only to a viewer who may read security events).</summary>
public sealed record SecurityEventLine(Guid Id, DateTimeOffset At, string Type, string Severity, string? Subject);

/// <summary>
/// The security dashboard (FR-ADM-SEC-01; slice S1.74a): failed sign-ins, locked accounts, multi-factor coverage, privileged users, API keys near their end,
/// accounts not used for the report's inactive days, the licence state and recent security events (null when the viewer may not read security events).
/// </summary>
public sealed record SecurityDashboard(
    DateTimeOffset At,
    SecurityCount FailedSignIns,
    long LockedAccounts,
    MfaCoverage Mfa,
    long ApiKeysNearExpiry,
    int ApiKeyNoticeDays,
    long StaleAccounts,
    int StaleDays,
    LicenceTile Licence,
    IReadOnlyList<SecurityEventLine>? RecentEvents);

public interface ISecurityDashboard
{
    /// <summary>The dashboard now; null when the caller may not read it.</summary>
    Task<SecurityDashboard?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The classes the bound customer's administrators gave to fields (FR-ADM-SEC-05), read from the cached settings snapshot; the hosts put it in
/// <see cref="Erp.BuildingBlocks.Application.Security.FieldClassOverlay.Current"/> for each request and job.
/// </summary>
public interface IFieldClassOverlaySource
{
    Task<Erp.BuildingBlocks.Application.Security.FieldClassOverlay?> CurrentAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The field classes of the customer a scope is bound to (FR-ADM-SEC-05). Every place that binds a customer puts the answer in force <b>itself</b>, null included, in the method that then does the work:
/// <c>FieldClassOverlay.Current = await services.FieldClassesOfCustomerAsync(ct)</c>. The value belongs to the flow of the method that sets it and is gone when an awaited method returns, so a helper that
/// sets it for its caller does nothing (R-3195; test <c>FieldClassBindingTests</c>).
/// </summary>
public static class FieldClassBinding
{
    public static Task<Erp.BuildingBlocks.Application.Security.FieldClassOverlay?> FieldClassesOfCustomerAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService(typeof(IFieldClassOverlaySource)) is IFieldClassOverlaySource classes
            ? classes.CurrentAsync(cancellationToken)
            : throw new InvalidOperationException("The host that binds a customer registers IFieldClassOverlaySource: without it the customer's field classes would be ignored in silence.");
    }
}

/// <summary>A class an administrator gave a field (FR-ADM-SEC-05), with the class the data design gives it.</summary>
public sealed record FieldClassificationView(Guid Id, string Resource, string FieldKey, string? DesignClass, string FieldClass, string Reason, DateTimeOffset CreatedAt, Guid CreatedBy,
    DateTimeOffset? EndedAt, Guid? PendingEndRequestId);

/// <summary>A new class for a field: the resource, the field key (custom fields as <c>custom.&lt;code&gt;</c>), the class and why.</summary>
public sealed record FieldClassificationRequest(string? Resource, string? FieldKey, string? FieldClass, string? Reason);

/// <summary>
/// Administrators' field classes (FR-ADM-SEC-05; slice S1.74a, R-1266): read with <see cref="SecurityAdminPermissions.ClassificationsRead"/>; adding a class (a
/// tightening) is immediate with <see cref="SecurityAdminPermissions.ClassificationsManage"/>; ending one (a loosening) waits for a second person.
/// </summary>
public interface IFieldClassifications
{
    Task<IReadOnlyList<FieldClassificationView>?> ListAsync(CancellationToken cancellationToken);

    Task<AccessResult> AddAsync(FieldClassificationRequest request, CancellationToken cancellationToken);

    Task<AccessResult> EndAsync(Guid id, string? reason, CancellationToken cancellationToken);
}

/// <summary>
/// One key that protects the customer (FR-ADM-SEC-04): what it protects, its version, since when it is in use, when its rotation is due (from <c>iam.keys.rotation_days</c>)
/// and who may rotate it (<c>operator</c>: the vendor's or the installation's operator, with the migrator; <c>not_rotated</c>: per-person keys, destroyed on erasure instead).
/// Never key material.
/// </summary>
public sealed record KeyStatus(string Purpose, string Version, DateTimeOffset? Since, DateTimeOffset? RotationDue, bool Overdue, string RotatedBy, long? Count = null);

/// <summary>The keys page (FR-ADM-SEC-04; slice S1.74a): the status of every key that protects the customer.</summary>
public sealed record KeysPage(DateTimeOffset At, int RotationDays, IReadOnlyList<KeyStatus> Keys)
{
    /// <summary>S1.74a2 (R-1380): whether this installation lets the tenant administrator rotate the field key (on premises only; SaaS keys are the vendor's).</summary>
    public bool FieldKeyRotationAllowed { get; init; }

    /// <summary>S1.74a2 (R-1380): the latest field-key rotation, or null when none was asked.</summary>
    public FieldKeyRotationView? FieldKeyRotation { get; init; }
}

/// <summary>
/// A field-key rotation as the keys page shows it (S1.74a2, R-1380): the held request (pending, approved or rejected), the job's state and progress, the versions
/// and, when finished, how many values were re-encrypted and how many stay under an older version and why (a locked record refused the change, or the value
/// did not open with its column's purpose). The older versions stay readable. <paramref name="ErrorKey"/> and <paramref name="NextTryAt"/> (S1.74d3, additive): why the last
/// attempt stopped, and when the next one starts (null: none is planned).
/// </summary>
public sealed record FieldKeyRotationView(Guid RequestId, string RequestStatus, Guid RequestedBy, Guid? DecidedBy, DateTimeOffset RequestedAt, string? JobStatus, decimal? ProgressPct,
    int? FromVersion, int? ToVersion, long? Reencrypted, long? KeptLocked, long? KeptUnreadable, IReadOnlyList<string> ColumnsNotCovered,
    string? ErrorKey = null, DateTimeOffset? NextTryAt = null);

/// <summary>Asks for a field-key rotation (S1.74a2, FR-ADM-SEC-04, R-1380).</summary>
public interface IFieldKeyRotation
{
    /// <summary>Holds the rotation for a second person; refused in SaaS, while one is pending or running, or without <c>iam.keys.rotate</c>.</summary>
    Task<AccessResult> RequestAsync(string? reason, CancellationToken cancellationToken);
}

public interface IKeyStatus
{
    /// <summary>The status of the customer's keys; null when the caller may not read it.</summary>
    Task<KeysPage?> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>One role the user holds today and what it says about the question (FR-ADM-ROL-05).</summary>
/// <param name="RoleId">The role.</param>
/// <param name="RoleCode">Its code.</param>
/// <param name="CompanyId">The company the assignment is for; null: every company.</param>
/// <param name="ValidFrom">The assignment's first day.</param>
/// <param name="ValidTo">The day it ends; null: no end.</param>
/// <param name="Source">How the user holds it: <c>direct</c>, or <c>group:&lt;code&gt;</c>.</param>
/// <param name="HoldsPermission">The role holds the permission asked about.</param>
/// <param name="Scope">The role's data scope on the resource (<c>all</c>, <c>own</c>, <c>direct_team</c>, <c>subtree</c>, <c>org_units</c>, <c>branches</c>, <c>companies</c>), or null: none, so the role reaches no record.</param>
/// <param name="ReachesRecord">With a record: the role's scope (and the company of the assignment) reaches it; null without a record.</param>
/// <param name="FieldLevel">With a field: the role's access to it (<c>hidden</c>, <c>masked</c>, <c>read_only</c>, <c>editable</c>).</param>
/// <param name="ChangesField">With a field (S1.98, R-3021): whether the role can really change it: its rule leaves the field open, it holds the resource's right <c>update</c>, and it reaches the record; null when the
/// resource has no such right and other functions change its records.</param>
/// <param name="FieldRule">Which rule gave the field level: the field's own rule, the rule of its class (<c>class:personal</c>) or <c>default</c>.</param>
public sealed record AccessExplainRole(
    Guid RoleId, string RoleCode, string Source, Guid? CompanyId, DateOnly ValidFrom, DateOnly? ValidTo, bool HoldsPermission, string? Scope, bool? ReachesRecord, string? FieldLevel, string? FieldRule,
    bool? ChangesField = null);

/// <summary>
/// The answer of the effective-access viewer (FR-ADM-ROL-05; slice S1.74a, R-1262): whether the user may do the action, on the record when one is named, the field's
/// resulting level when one is named, its class (with an administrator's class, FR-ADM-SEC-05), and every role with its part in the answer. The roles of an account that is not
/// active give nothing today, because the person cannot sign in: <c>AccountActive</c> says so (S1.98, R-3021). A record named by its number is answered with that number and never with its id, and
/// <c>Unread</c> says that the caller may not read it, so a "no" may also mean that there is no such record (G26, B117).
/// </summary>
public sealed record AccessExplanation(Guid UserId, string Permission, string Resource, Guid? RecordId, bool Allowed, string? Field, string? FieldClass, string? FieldLevel,
    IReadOnlyList<AccessExplainRole> Roles, bool AccountActive = true, bool? ChangesField = null, string? RecordNumber = null, bool Unread = false);

public interface IAccessExplainer
{
    /// <summary>
    /// Explains a user's access; null when the caller may not use the viewer, or the user, the permission, the record or the field does not exist or the caller may not
    /// read the record (the viewer learns nothing about records it cannot see).
    /// </summary>
    Task<AccessExplanation?> ExplainAsync(Guid userId, string permission, Guid? recordId, string? field, CancellationToken cancellationToken);

    /// <summary>
    /// The same about one record named by its number in a company, for the kinds a module names as ordinary (<see cref="Erp.Kernel.Contracts.Access.IExplainableRecord"/>; G26, B117, R-3926): the caller need not read the record and
    /// learns nothing of it, not even whether it exists; the question is written to the access log. Null as above, for every other kind, and for a company the caller's right does not cover.
    /// </summary>
    Task<AccessExplanation?> ExplainNumberAsync(Guid userId, string permission, Guid companyId, string number, string? field, CancellationToken cancellationToken);
}

/// <summary>Roles of the customer written as <c>role</c> objects of a configuration package (FR-ADM-ROL-12; slice S1.74a, R-1263), each in the pack source file shape.</summary>
public interface IRoleExport
{
    /// <summary>The roles named (all of the customer's own and pack roles when none is named); null when the caller may not read roles.</summary>
    Task<IReadOnlyList<System.Text.Json.Nodes.JsonObject>?> ExportAsync(IReadOnlyList<string>? codes, CancellationToken cancellationToken);
}
