using Erp.Kernel.Contracts.Access;

namespace Erp.Kernel.Application.Access;

/// <summary>One security alert rule as the rules page shows it (FR-ADM-SEC-03; slice S1.74a).</summary>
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
    long RowVersion);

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
/// (1 to 1,440 minutes); <c>bulk_export</c> names a row count (1 to 50,000; an export with a sensitive class always counts); the other kinds take neither; a rule tells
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
            SecurityAlertKinds.BulkExport => threshold is >= 1 and <= 50000 && window is null,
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
public sealed record KeysPage(DateTimeOffset At, int RotationDays, IReadOnlyList<KeyStatus> Keys);

public interface IKeyStatus
{
    /// <summary>The status of the customer's keys; null when the caller may not read it.</summary>
    Task<KeysPage?> ReadAsync(CancellationToken cancellationToken);
}
