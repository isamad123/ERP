namespace Erp.Hrm.Contracts.Attendance;

/// <summary>
/// Permissions of project timesheets (slice S1.90, CR-216, R-2732; FR-HRM-ATT-22). The three lists (<c>hrm.timesheet_clients</c>, <c>hrm.timesheet_projects</c>,
/// <c>hrm.timesheet_project_tasks</c>) keep their generated codes; weeks and entries have no generated API, so their codes are declared in permissions.json.
/// </summary>
public static class TimesheetPermissions
{
    /// <summary>Enter, send and correct one's own hours. Nobody enters hours for somebody else, whatever the data scope (R-2723).</summary>
    public const string Create = "hrm.timesheets.create";

    /// <summary>Read sent and approved weeks inside the data scope; never somebody else's draft.</summary>
    public const string Read = "hrm.timesheets.read";

    /// <summary>Open the timesheet reports inside the data scope of the grant.</summary>
    public const string ReportsRead = "hrm.timesheet_reports.read";

    public const string ProjectsRead = "hrm.timesheet_projects.read";

    public const string ProjectsUpdate = "hrm.timesheet_projects.update";

    public static IReadOnlyList<string> HandWritten { get; } = [Create, Read, ReportsRead];
}

/// <summary>The approval type of a week (slice S1.90, R-2724).</summary>
public static class TimesheetEvents
{
    public const string DocumentType = "hrm.timesheet";
}
