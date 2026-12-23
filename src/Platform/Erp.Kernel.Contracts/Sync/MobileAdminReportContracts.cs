using System.Text.Json.Nodes;

namespace Erp.Kernel.Contracts.Sync;

/// <summary>The window a mobile administrator report covers (slice S1.69d item 19): whole days, both included, at most <see cref="MobileAdminReportCodes.MostDays"/>.</summary>
public sealed record MobileReportWindow(DateOnly From, DateOnly To);

/// <summary>One page of a mobile administrator report: rows as JSON objects (counts and codes only, never a name, address or token), a summary and the next offset.</summary>
public sealed record MobileReportPage(IReadOnlyList<JsonObject> Rows, JsonObject Summary, int? Next, int Total);

/// <summary>
/// The kernel's read of how the phone app is used, for the administrators' reports of 13A.3 (slice S1.69d item 19; FR-HRM-RPT-07). Every answer is an aggregate over the registered phones, the
/// sessions, the receipts of phone actions, the sign-in attempts and the messages sent: counts by platform, version, state, day, function and event, never one person's name, address,
/// installation identifier or token. The caller (a module's report endpoint) decides who may ask; HR never reads the kernel's tables itself.
/// </summary>
public interface IMobileAdminReports
{
    /// <summary>The codes of the reports, in order.</summary>
    IReadOnlyList<string> Codes { get; }

    /// <summary>The columns of a report's rows (the export's columns); null for an unknown code.</summary>
    IReadOnlyList<string>? ColumnsOf(string code);

    /// <summary>One report over a window, a page at a time; null for an unknown code.</summary>
    Task<MobileReportPage?> ReadAsync(string code, MobileReportWindow window, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>The window when none is asked for: the 30 days up to today (the injected clock's UTC date).</summary>
    MobileReportWindow DefaultWindow();

    /// <summary>The refusal key of a window that is out of order or too long; null when it is acceptable.</summary>
    string? Check(MobileReportWindow window);
}

/// <summary>The codes and limits of the mobile administrator reports.</summary>
public static class MobileAdminReportCodes
{
    public const string Devices = "devices";
    public const string Usage = "usage";
    public const string SignIns = "sign_ins";
    public const string SyncStatus = "sync_status";
    public const string SyncFailures = "sync_failures";
    public const string Notifications = "notifications";

    public const int MostDays = 92;
    public const string RangeOrder = "errors.hrm.report.range_order";
    public const string RangeTooLong = "errors.hrm.report.range_too_long";

    public static IReadOnlyList<string> All { get; } = [Devices, Usage, SignIns, SyncStatus, SyncFailures, Notifications];
}
