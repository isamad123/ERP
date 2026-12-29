using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Identity;

/// <summary>
/// Permissions of the device registry (slice S1.61a Build items 1, 2 and 4; FR-KRN-SYN-01, FR-HRM-MOB-24, MOB-25, MOB-28): reading the phones of the
/// customer's people and managing them (trust, block, revoke with the wipe command). A person's own phones are read and revoked with <c>iam.self.manage</c>.
/// </summary>
public static class DevicePermissions
{
    public const string Read = "iam.devices.read";
    public const string Manage = "iam.devices.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Read, "iam", "permissions.iam.devices.read", true),
        new(Manage, "iam", "permissions.iam.devices.manage", true),
    ];
}

/// <summary>Codes of the mobile platform shared by the kernel's pipeline and the modules (slice S1.61a).</summary>
public static class MobileCodes
{
    /// <summary>The access-token claim that names the registered phone of a device-bound session (KER-07); absent on a browser session.</summary>
    public const string DeviceClaim = "did";

    /// <summary>The D-24 entitlement key of the mobile apps (the existing add-on key of the catalogue); every mobile endpoint and device sign-in needs it.</summary>
    public const string Entitlement = "mobile.apps";

    /// <summary>The held-change kind of trusting a phone while <c>iam.device.trust_needs_second_person</c> is on.</summary>
    public const string HeldTrust = "iam.device.trust";

    /// <summary>The daily job that tells administrators about wipes the phone has not confirmed.</summary>
    public const string WipeReminderJob = "kernel.device_wipe_reminders";

    /// <summary>
    /// The function a phone is asked for before it shows or hands out pay, the same one for a payslip, a pay result and every file that holds such data (R-2626); it is on the shipped lists of
    /// <c>iam.device.trusted_functions</c> and <c>iam.step_up.actions</c>.
    /// </summary>
    public const string PayFunction = "hrm.payslip.view";

    public const string ErrorNotTrusted = "errors.iam.device.not_trusted";
    public const string ErrorStepUpRequired = "errors.iam.step_up.required";
}

/// <summary>The answer of <see cref="IDeviceSessionGate"/>: allowed, or refused with a localization key (the endpoint answers 403 with it).</summary>
public sealed record DeviceGateResult(bool Allowed, string? ErrorKey)
{
    public static DeviceGateResult Yes { get; } = new(true, null);
}

/// <summary>
/// The gate a module asks before a function a phone may need to be trusted for, or that asks the person to prove the password again (slice S1.61a Build
/// items 2 and 3; FR-HRM-MOB-25, MSEC-09, FR-KRN-IAM-19). It answers for the signed-in request only: a browser session is always allowed (the Release 1.0
/// web rules are unchanged); a device-bound session is refused <see cref="MobileCodes.ErrorNotTrusted"/> when the function is in
/// <c>iam.device.trusted_functions</c>, a trusted phone is required for the person and the phone is not trusted, and
/// <see cref="MobileCodes.ErrorStepUpRequired"/> when the function is in <c>iam.step_up.actions</c> and the session has no step-up within
/// <c>iam.step_up.minutes</c>. In-process; the module still checks its own permission, scope and field rules.
/// </summary>
public interface IDeviceSessionGate
{
    Task<DeviceGateResult> CheckAsync(string functionCode, CancellationToken cancellationToken);
}

/// <summary>
/// Endpoint metadata of a route that asks <see cref="IDeviceSessionGate"/> before it runs (review S1.61a M1): the integration tests find every reveal and payslip
/// route by it, so a later route serving the same data cannot forget the gate.
/// </summary>
public sealed record DeviceGateMetadata(string FunctionCode);

/// <summary>
/// Endpoint metadata of an address written by hand that shows fields of these tables as they are stored, without asking the field rules (R-3190). When a customer makes a field of one of them pay
/// (FR-ADM-SEC-05), a phone passes the check of pay first, because no rule leaves the field out there. For every caller, the address leaves out what the customer classed and the caller may not read (R-3202).
/// </summary>
public sealed record PlainTablesMetadata(IReadOnlyList<PlainTable> Tables)
{
    /// <summary>The address shows these fields by design, such as the caller's own records: nothing is left out for a class.</summary>
    public bool ByDesign { get; init; }

    /// <summary>The table whose records are shown by design to the person they are about (R-3251): <see cref="IOwnRecord"/> says whether this request is about the caller.</summary>
    public string? Own { get; init; }

    /// <summary>The table whose record the address names (<c>{id}</c>): its fields are judged for that record, not for every row.</summary>
    public string? Record { get; init; }
}

/// <summary>Whether a request is about the caller's own record (R-3251), answered by the module that owns the table.</summary>
public interface IOwnRecord
{
    string Table { get; }

    /// <param name="id">The record the address names (<c>{id}</c>), if any.</param>
    /// <param name="arguments">What the endpoint was called with, the body included.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    ValueTask<bool> IsOwnAsync(Guid? id, IReadOnlyList<object?> arguments, CancellationToken cancellationToken);
}

/// <summary>One such table; <paramref name="Columns"/>: only these are shown (none named: any of its fields may be).</summary>
public sealed record PlainTable(string Table, params string[] Columns)
{
    public bool Shows(string column) => Columns.Length == 0 || Columns.Contains(column, StringComparer.Ordinal);

    /// <summary>
    /// For a table without a read permission of its own (a part of another record): the permissions its pages ask, of which the first the caller holds decides, and the table whose data scope opens its rows.
    /// </summary>
    public (string Scope, string[] Permissions)? ReadWith { get; init; }

    /// <summary>The names in the answer that show the column, or a figure worked out from it, besides the column's own name in JSON (R-3202).</summary>
    public IReadOnlyDictionary<string, string[]> Names { get; init; } = new Dictionary<string, string[]>(StringComparer.Ordinal);

    /// <summary>The column's own name in JSON and those the page gives it.</summary>
    public IEnumerable<string> NamesOf(string column)
    {
        ArgumentNullException.ThrowIfNull(column);
        var parts = column.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return [string.Concat(parts.Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..])), .. Names.TryGetValue(column, out var more) ? more : []];
    }

    /// <summary>Columns whose field rules the address's service asks itself (R-3202).</summary>
    public IReadOnlyList<string> Asked { get; init; } = [];

    /// <summary>Columns the server works out from other values: the address leaves them out like the others, but saving them anew changes nothing the caller typed blind (R-3202).</summary>
    public IReadOnlyList<string> WorkedOut { get; init; } = [];
}

/// <summary>
/// What the registry knows about the phone of the signed-in device-bound session (slice S1.64b Build item 7; FR-HRM-ATT-46, -65): its id, platform and app version as
/// registered, and the risk signals the app last reported that are true (for example <c>mock_location_seen</c>). Recorded with a punch as evidence, never trusted alone.
/// </summary>
public sealed record CurrentDeviceFacts(Guid DeviceId, string Platform, string? AppVersion, IReadOnlyList<string> RiskSignals);

/// <summary>
/// The facts of the signed-in phone for a module that records evidence (slice S1.64b, additive kernel contract): null for a browser or API-key request. A module never
/// reads the device registry itself (architecture test <c>MobileDeviceTests</c>).
/// </summary>
public interface ICurrentDevice
{
    Task<CurrentDeviceFacts?> FactsAsync(CancellationToken cancellationToken);
}
