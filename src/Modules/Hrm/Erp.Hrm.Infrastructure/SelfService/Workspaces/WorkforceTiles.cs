using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Infrastructure.Attendance.Reports;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService.Workspaces;

/// <summary>
/// The workforce tiles of the HR workspace (slice S1.69b; FR-HRM-WSP-18). Each tile asks its own permission and reads the data scope of its own table, with the very query its list
/// uses: headcount is the employments the caller may read, attendance is the dashboard's one classification of those people, leave and exceptions and requests are the totals of the
/// workspace sources. A tile the caller may not see is absent. Nothing here reads an amount, a location or a person's name.
/// </summary>
internal sealed class WorkforceTiles(WorkspaceReader r, IClock clock, ITeamDayClassifier classifier, IEnumerable<IWorkspaceSource> sources, IPermissionChecker permissions) : IWorkforceTiles
{
    private static readonly string[] Current = ["active", "on_notice"];

    public async Task<PeopleResult> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.WorkspaceHr, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        object? headcount = null;
        object? attendance = null;
        if (await r.HasAsync("hrm.employments.read", cancellationToken).ConfigureAwait(false))
        {
            var people = (await r.InScopeAsync(EmploymentAccess.Scope, cancellationToken).ConfigureAwait(false)).Where(e => Current.Contains(e.Status));
            headcount = new { total = await people.CountAsync(cancellationToken).ConfigureAwait(false), link = "/people/employees" };
            if (await r.HasAsync(AttendanceReportPermissions.Dashboard, cancellationToken).ConfigureAwait(false))
            {
                var day = await classifier.ClassifyAsync(people, cancellationToken).ConfigureAwait(false);
                int N(string s) => day.Count(p => p.Status == s);
                attendance = new
                {
                    asOf = clock.UtcNow,
                    headcount = day.Count,
                    present = N(DashboardStatuses.Present) + N(DashboardStatuses.Late),
                    late = N(DashboardStatuses.Late),
                    absent = N(DashboardStatuses.Absent),
                    onLeave = N(DashboardStatuses.OnLeave),
                    onDuty = N(DashboardStatuses.OnDuty),
                    notYetPunched = N(DashboardStatuses.NotYetPunched),
                    link = "/time/dashboard",
                };
            }
        }

        // A source answers an empty result without the right, so each tile checks the permission of its own source first: a tile is absent, never zero.
        var rights = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["leave_requests"] = await r.HasAsync("hrm.leave_requests.read", cancellationToken).ConfigureAwait(false),
            ["attendance_exceptions"] = await r.HasAsync("hrm.attendance_exceptions.read", cancellationToken).ConfigureAwait(false),
            ["service_requests"] = await r.HasAsync(SelfServicePermissions.ServiceHandle, cancellationToken).ConfigureAwait(false),
            ["change_requests"] = await r.HasAsync("hrm.change_requests.read", cancellationToken).ConfigureAwait(false),
        };
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var source in sources.Where(s => s.Workspace == TeamNames.WorkspaceHr && rights.GetValueOrDefault(s.Code)))
        {
            totals[source.Code] = (await source.ReadAsync(new WorkspaceQuery(TeamNames.WorkspaceHr, 1), cancellationToken).ConfigureAwait(false)).Total;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            headcount,
            attendance,
            leave = totals.TryGetValue("leave_requests", out var leave) ? new { waiting = leave, link = "/approvals" } : null,
            exceptions = totals.TryGetValue("attendance_exceptions", out var open) ? new { open, link = "/time/exceptions" } : null,
            requests = totals.ContainsKey("service_requests") || totals.ContainsKey("change_requests")
                ? new { service = totals.GetValueOrDefault("service_requests"), change = totals.GetValueOrDefault("change_requests") }
                : null,
        });
    }
}
