namespace Erp.Hrm.Contracts.SelfService;

/// <summary>Permissions of the portal's hand-written actions (the generated writes of both request tables are closed).</summary>
public static class SelfServicePermissions
{
    public const string ChangeCreate = "hrm.change_requests.create";
    public const string ServiceCreate = "hrm.service_requests.create";
    public const string ServiceCancel = "hrm.service_requests.cancel";

    /// <summary>HR works the queue of requests that are not letters: takes one up, fulfils or rejects it.</summary>
    public const string ServiceHandle = "hrm.service_requests.handle";

    /// <summary>S1.26b: read the people one manages (the data scope of the grant decides who), their calendar, and the requests made for them.</summary>
    public const string TeamRead = "hrm.team.read";

    /// <summary>S1.26b: ask for a change or a service for a person of one's team (never for oneself; the acting user is recorded, FR-XM-32).</summary>
    public const string TeamRequest = "hrm.team.request";

    /// <summary>S1.26b: open the HR workspace and the payroll workspace; each source also needs its own read permission and scope.</summary>
    public const string WorkspaceHr = "hrm.workspace.hr";
    public const string WorkspacePayroll = "hrm.workspace.payroll";

    public static IReadOnlyList<string> HandWritten { get; } = [ChangeCreate, ServiceCreate, ServiceCancel, ServiceHandle, TeamRead, TeamRequest, WorkspaceHr, WorkspacePayroll];
}
