using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// Permissions of the report schedule administration (slice S1.74b2, FR-ADM-OPS-10, R-1523). Managing sees every schedule of the customer (owners, recipients, failures)
/// and may create, change, pause, resume and end them; it never gives the right to read what a schedule exports (each recipient's export runs with their own rights).
/// </summary>
public static class ReportSchedulePermissions
{
    public const string Manage = "itg.report_schedules.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Manage, "itg", "permissions.itg.report_schedules.manage", true)];
}

/// <summary>Codes of the scheduled report delivery.</summary>
public static class ReportScheduleCodes
{
    public const string DeliveryJob = "kernel.report_delivery";
    public const string RunJob = "kernel.report_schedule_run";
    public const string Table = "itg.report_schedules";
    public const string ReadyEvent = "kernel.report_schedule.ready";
    public const string ReadyNotice = "itg.report_ready";

    /// <summary>Failed runs in a row after which a schedule is paused until a person resumes it.</summary>
    public const int PauseAfterFailedRuns = 3;
}

/// <summary>
/// A schedule as a person writes it. <paramref name="RowVersion"/> (S1.99, optional): the version the person read; a change over a newer one is refused. <paramref name="Labels"/> (S1.99, optional): the headings of the
/// file by column, as the person saw them; without them the file carries the field names.
/// </summary>
public sealed record ReportScheduleRequest(string Name, string Source, string Format, JsonElement? Query, string? Search, string? Sort, IReadOnlyList<string>? Columns, string? Language,
    Guid? CompanyId, IReadOnlyList<Guid> Recipients, string Frequency, string RunTime, string? TimeZone, int? Weekday, int? MonthDay,
    long? RowVersion = null, IReadOnlyDictionary<string, string>? Labels = null);

/// <summary>A schedule. <paramref name="Definition"/> (S1.99): what each file is made from (query, search, sort, language, columns, labels), so that a change keeps what the person does not touch.</summary>
public sealed record ReportScheduleView(Guid Id, string Name, string Source, string Format, string Status, Guid OwnerId, string? OwnerName, Guid CompanyId, IReadOnlyList<ReportRecipientView> Recipients,
    string Frequency, string RunTime, string TimeZone, int? Weekday, int? MonthDay, DateTimeOffset NextRunAt, DateTimeOffset? LastRunAt, int ConsecutiveFailures, string? PausedReason,
    int FailedRunsLast30Days, DateTimeOffset CreatedAt, JsonElement? Definition = null, long RowVersion = 0);

/// <summary>A recipient. <paramref name="Active"/> (S1.99, R-3126) is false when the account can no longer receive a file; a schedule that names such a person is refused until somebody takes them out.</summary>
public sealed record ReportRecipientView(Guid UserId, string? Name, bool Active = true);

/// <summary>One recipient's run of a schedule: <see cref="Status"/> queued, delivered or failed.</summary>
public sealed record ReportScheduleRunView(Guid Id, Guid ScheduleId, Guid RecipientUserId, string? RecipientName, DateTimeOffset DueAt, string Status, Guid? ExportId, string? ErrorKey, DateTimeOffset? NotifiedAt);

public interface IReportScheduleService
{
    Task<IReadOnlyList<ReportScheduleView>> ListAsync(string? status, CancellationToken cancellationToken);

    Task<ReportScheduleView> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<ReportScheduleView> CreateAsync(ReportScheduleRequest request, CancellationToken cancellationToken);

    Task<ReportScheduleView> ChangeAsync(Guid id, ReportScheduleRequest request, CancellationToken cancellationToken);

    Task<ReportScheduleView> PauseAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Switches a paused schedule on again; the failure count starts again and the next run is the next time of the schedule.</summary>
    Task<ReportScheduleView> ResumeAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Ends a schedule: it is deleted with its run log kept as history by the audit trail (a schedule is never run again).</summary>
    Task EndAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReportScheduleRunView>> RunsAsync(Guid id, int limit, CancellationToken cancellationToken);

    /// <summary>The runs that failed in the last 30 days across all schedules (the failure list of the administration view).</summary>
    Task<IReadOnlyList<ReportScheduleRunView>> FailuresAsync(int limit, CancellationToken cancellationToken);
}

public sealed class ReportScheduleException(int status, string errorKey) : Exception(errorKey)
{
    public const string NotFound = "errors.report_schedule.not_found";
    public const string Invalid = "errors.report_schedule.invalid";
    public const string NameTaken = "errors.report_schedule.name_taken";
    public const string Recipients = "errors.report_schedule.recipients_invalid";
    public const string NeedsApproval = "errors.report_schedule.needs_approval";
    public const string NeedsReason = "errors.report_schedule.needs_reason";
    public const string TimeInvalid = "errors.report_schedule.time_invalid";
    public const string NotPaused = "errors.report_schedule.not_paused";
    public const string Changed = "errors.data.concurrency_conflict";

    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}
