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
