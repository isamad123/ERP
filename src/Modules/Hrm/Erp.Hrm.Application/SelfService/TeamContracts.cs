using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.SelfService;

/// <summary>Names of the manager portal, the workspaces and client availability (slice S1.26b; FR-HRM-SSP-02, -03, -10, GHR-09, GHR-12, FR-XM-32).</summary>
public static class TeamNames
{
    public const string WorkspaceHr = "hr";
    public const string WorkspacePayroll = "payroll";

    /// <summary>The functions of the self-service portal a customer can switch off for the web client (<c>hrm.ssp.function.&lt;code&gt;.web</c>, SSP-10).</summary>
    public static readonly IReadOnlyList<string> Functions =
        ["profile", "change_requests", "service_requests", "delegation", "team", "team_requests", "workspace_hr", "workspace_payroll"];

    public static string WebSetting(string code) => $"hrm.ssp.function.{code}.web";

    /// <summary>The role workspaces the phone app can show (<c>hrm.ssp.workspace.&lt;code&gt;.mobile</c>, slice S1.69d, FR-HRM-MUX-02).</summary>
    public static readonly IReadOnlyList<string> MobileWorkspaces = ["manager", "hr", "executive"];

    public static string MobileSetting(string code) => $"hrm.ssp.workspace.{code}.mobile";
}

/// <summary>Error keys of the manager portal and the workspaces.</summary>
public static class TeamErrors
{
    public const string NotInScope = "errors.hrm.team.not_in_scope";
    public const string OwnRecord = "errors.hrm.team.own_record";
    public const string PersonNotCurrent = "errors.hrm.team.not_current";
}

/// <summary>A request a manager makes for a person of their team (FR-HRM-SSP-02, GHR-09): the acting user is the signed-in manager, the subject is the employment.</summary>
public sealed record TeamChangeInput(string? Kind, Guid? EntityId, JsonElement? Proposed);

/// <summary>A service request made for a team member; a letter kind waits in HR's queue (HR drafts the letter).</summary>
public sealed record TeamServiceInput(string? Kind, string? Note, string? Language);

/// <summary>
/// One thing waiting in a workspace. Never carries a salary amount; the owner is the person or role who has to act. <see cref="Since"/> is the company date it began waiting and <see cref="AgeDays"/> the whole days since then in the company's calendar (slice S1.69b) and <see cref="Detail"/> a short code the screen has a text for (for example the verification state of a change).
/// </summary>
public sealed record WorkspaceItem(
    string Source,
    string Kind,
    string Id,
    string? EmployeeNo,
    string? Subject,
    string OwnerKind,
    Guid? OwnerUserId,
    DateOnly? Due,
    string Status,
    string Link,
    string? Action,
    DateOnly? Since = null,
    string? Detail = null,
    int? AgeDays = null);

/// <summary>What a source needs to read: the company-independent view of the caller, and the company's today is each source's own business.</summary>
public sealed record WorkspaceQuery(string Workspace, int Take);

/// <summary>The items one source contributes (a source asks its own permission and data scope; it returns nothing when the caller has none).</summary>
public sealed record WorkspaceSourceResult(string Source, int Total, IReadOnlyList<WorkspaceItem> Items);

/// <summary>
/// A source of workspace items (slice S1.26b, SSP-03). A module adds a source by registering one: the workspace service asks every source of the workspace the caller
/// may open, merges the items by due date and counts each source (a source that is not licensed or not allowed answers an empty result).
/// </summary>
public interface IWorkspaceSource
{
    /// <summary>The stable code of the source (a lower-case word; a text key is <c>workspace.source.&lt;code&gt;</c>).</summary>
    string Code { get; }

    /// <summary>The workspace the source belongs to: <c>hr</c> or <c>payroll</c>.</summary>
    string Workspace { get; }

    Task<WorkspaceSourceResult> ReadAsync(WorkspaceQuery query, CancellationToken cancellationToken);
}

/// <summary>The manager portal, the workspaces and function availability (slice S1.26b). The same services serve any later mobile client (SSP-09, GHR-12).</summary>
public interface ITeamPortal
{
    /// <summary>The people the caller manages by the data scope of their role: never the caller's own record.</summary>
    Task<PeopleResult> MembersAsync(string? search, int page, int pageSize, CancellationToken cancellationToken);

    /// <summary>Holidays, approved leave and contract and probation ends of the team between two dates.</summary>
    Task<PeopleResult> CalendarAsync(DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken);

    /// <summary>The rules a manager sees when asking for a team member: the same kinds and service kinds as the member's own, and which kinds are closed.</summary>
    Task<PeopleResult> RulesAsync(Guid employmentId, CancellationToken cancellationToken);

    /// <summary>The kinds of service a manager can ask for (the same option list as the member's own).</summary>
    Task<PeopleResult> TeamServiceKindsAsync(CancellationToken cancellationToken);

    /// <summary>A change request made for a team member (always waits for approval, even a kind the person may change directly).</summary>
    Task<PeopleResult> RequestChangeAsync(Guid employmentId, TeamChangeInput input, CancellationToken cancellationToken);

    /// <summary>A service request made for a team member.</summary>
    Task<PeopleResult> RequestServiceAsync(Guid employmentId, TeamServiceInput input, CancellationToken cancellationToken);

    /// <summary>The requests made for team members by the caller or anyone else in the data scope, with who acted.</summary>
    Task<PeopleResult> RequestsAsync(CancellationToken cancellationToken);
}

/// <summary>The HR and payroll workspaces (slice S1.26b, FR-HRM-SSP-03).</summary>
public interface IWorkspaceService
{
    Task<PeopleResult> ReadAsync(string workspace, string? source, int page, int pageSize, CancellationToken cancellationToken);

    /// <summary>For each function: is it available for the web client (SSP-10)?</summary>
    Task<PeopleResult> FunctionsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The manager's day view of the team (slice S1.69a, FR-HRM-WSP-01, -02, -09, -10, -11): who is in, late, absent, on leave or on duty today in the company's date, from the
/// attendance dashboard's one classification, so a count equals its list. The people are the caller's team (the data scope of their role on employments, never their own record).
/// A contact is offered only with the permission, the data scope and the field rule of the contact value; the client opens it with a <c>tel:</c> or <c>mailto:</c> link.
/// </summary>
public interface ITeamDay
{
    Task<PeopleResult> TodayAsync(string? status, int page, int pageSize, CancellationToken cancellationToken);
}

/// <summary>
/// The HR workspace's workforce tiles (slice S1.69b, FR-HRM-WSP-18): headcount, attendance today, leave, exceptions and requests for the people in the caller's data scope (an HR business
/// partner's assigned units are their data scope). Every count is worked out by the same scoped query as the list behind it, so a count equals its list; a tile the caller has no
/// permission for is left out of the answer, never shown as zero.
/// </summary>
public interface IWorkforceTiles
{
    Task<PeopleResult> ReadAsync(CancellationToken cancellationToken);
}

