using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Timesheets;

/// <summary>One cell of the grid as sent (slice S1.90, FR-HRM-ATT-22): a day, a project, optionally one of its tasks, billable or not, whole minutes and what was done.</summary>
public sealed record TimesheetEntryInput(DateOnly? Date, Guid? ProjectId, Guid? TaskId, bool? Billable, int? Minutes, string? Note);

/// <summary>The whole week as entered; <paramref name="Submit"/> sends it for approval in the same step. <paramref name="EmploymentId"/> only picks among the caller's own employments.</summary>
public sealed record TimesheetWrite(Guid? EmploymentId, long? RowVersion, IReadOnlyList<TimesheetEntryInput>? Entries, bool Submit = false);

/// <summary>Why an approved week is corrected (FR-XM-05).</summary>
public sealed record TimesheetCorrection(Guid? EmploymentId, string? Reason);

/// <summary>Which of the caller's own employments (needed only by somebody with more than one).</summary>
public sealed record TimesheetOwn(Guid? EmploymentId);

/// <summary>The people who may book on a project, as a whole; the project's row version makes two editors notice each other.</summary>
public sealed record TimesheetMembersWrite(IReadOnlyList<Guid>? EmploymentIds, long? RowVersion);

/// <summary>The caller's own weeks of hours (slice S1.90, FR-HRM-ATT-22, R-2723 to R-2729). A day names the week that holds it.</summary>
public interface IMyTimesheets
{
    Task<PeopleResult> GetAsync(DateOnly day, Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> SaveAsync(DateOnly day, TimesheetWrite input, CancellationToken cancellationToken);

    /// <summary>Opens the next version of an approved week as a copy; the approved version stays in force until the correction is approved.</summary>
    Task<PeopleResult> CorrectAsync(DateOnly day, TimesheetCorrection input, CancellationToken cancellationToken);

    /// <summary>Gives a correction up; the approved version stays.</summary>
    Task<PeopleResult> GiveUpAsync(DateOnly day, Guid? employmentId, CancellationToken cancellationToken);
}

/// <summary>Sent weeks and who may book on a project (slice S1.90, R-2722, R-2732).</summary>
public interface ITimesheetService
{
    Task<PeopleResult> ListAsync(TimesheetListQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> MembersAsync(Guid projectId, CancellationToken cancellationToken);

    Task<PeopleResult> SetMembersAsync(Guid projectId, TimesheetMembersWrite input, CancellationToken cancellationToken);
}

/// <summary>Filters of the list of sent weeks; the weeks that hold a day of the period.</summary>
public sealed record TimesheetListQuery(Guid? CompanyId, string? Status, DateOnly? From, DateOnly? To, Guid? EmploymentId, int? Offset, int? Limit);

/// <summary>
/// Filters of the reports: <paramref name="By"/> project, client or person; <paramref name="Period"/> none, week or month; <paramref name="Waiting"/> adds weeks that wait for approval (R-2733);
/// <paramref name="NoClient"/> keeps the company's own work, the projects without a client.
/// </summary>
public sealed record TimesheetReportQuery(
    Guid? CompanyId, DateOnly? From, DateOnly? To, string? By, string? Period, Guid? ProjectId, Guid? ClientId, bool? NoClient, Guid? EmploymentId, bool? Waiting, int? Offset, int? Limit);

public static class TimesheetReportCodes
{
    public const string Hours = "hours";
    public const string Entries = "entries";

    public static IReadOnlyList<string> All { get; } = [Hours, Entries];

    public static IReadOnlyList<string> Groups { get; } = ["project", "client", "person"];

    public static IReadOnlyList<string> Periods { get; } = ["none", "week", "month"];
}

/// <summary>The timesheet reports (slice S1.90, FR-HRM-ATT-22, R-2733): hours by project, client or person, and the single entries behind them, inside the data scope of the grant.</summary>
public interface ITimesheetReportService
{
    Task<PeopleResult> RunAsync(string code, TimesheetReportQuery query, CancellationToken cancellationToken);

    /// <summary>The same rows for a file, flat, or the refusal's key.</summary>
    Task<(IReadOnlyList<JsonObject> Rows, int? Next, string? Refusal)> ReadRowsAsync(string code, TimesheetReportQuery query, int offset, int limit, CancellationToken cancellationToken);
}
