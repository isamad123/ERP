using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api;

/// <summary>
/// The HR addresses that show fields of a table as they are stored, without asking the table's field rules (R-3190): the product gives none of those fields a class, so nothing had to be asked. A customer may
/// class them as pay; a phone then passes the check of pay before such an address. <b>A page that starts to ask the field rules (<c>IFieldAccess</c>) for a table leaves this list</b>; a new one that shows
/// a figure without asking them comes on it (test <c>PlainFigureTests</c>).
/// </summary>
public static class PlainTables
{
    private static readonly PlainTable Assignments = new("hrm.employment_assignments");
    private static readonly PlainTable Positions = new("hrm.positions");

    /// <summary>The start of the address (whole segments) and the tables it shows plainly.</summary>
    public static IReadOnlyList<(string Path, PlainTable[] Tables)> All { get; } =
    [
        // Posts and who holds them: the working share of a person, the budget of a post, and the sums of both.
        ("/api/hrm/org-chart", [Assignments, Positions]),
        ("/api/hrm/strength-report", [Assignments, Positions, new("hrm.headcount_budgets")]),
        ("/api/hrm/positions", [Assignments, Positions]),
        ("/api/hrm/jobs", [Positions]),
        ("/api/hrm/restructures", [Assignments, Positions]),
        ("/api/hrm/bulk-updates", [Assignments]),
        ("/api/hrm/recruitment/requisitions", [Assignments, Positions, new("hrm.requisitions")]),
        ("/api/hrm/planning/headcount-plans", [new("hrm.headcount_plans"), new("hrm.headcount_plan_lines")]),

        // What a course costs, and what it was to a person.
        ("/api/hrm/learning", [new("hrm.courses"), new("hrm.course_sessions"), new("hrm.session_enrollments"), new("hrm.learning_records")]),

        // Rates and tables of the company or the law.
        ("/api/hrm/pay/tax/tables", [new("hrm.statutory_tables"), new("hrm.statutory_table_rows")]),
        ("/api/hrm/pay-periods", [new("hrm.pay_period_rates"), new("hrm.exchange_rates")]),

        // Weights and progress of goals.
        ("/api/hrm/performance/goals", [new("hrm.goals"), new("hrm.goal_updates")]),
        ("/api/hrm/performance/my", [new("hrm.goals"), new("hrm.goal_updates")]),
        ("/api/hrm/performance/cycles/{id:guid}/goal-tree", [new("hrm.goals"), new("hrm.goal_updates")]),

        // Leave in days and hours.
        ("/api/hrm/leave-requests", [Leave.Requests, Leave.Days, Leave.Ledger]),
        ("/api/hrm/leave-ledger", [Leave.Ledger]),
        ("/api/hrm/leave/reports", [Leave.Requests, Leave.Days, Leave.Ledger]),
        ("/api/hrm/attendance/adjustments", [Leave.Days, Leave.Ledger]),
        ("/api/hrm/leave-calendar", [Leave.Requests, Leave.Days]),
        ("/api/hrm/me/leave", [Leave.Requests, Leave.Days, Leave.Ledger]),
        ("/api/hrm/my/leave-balances", [Leave.Ledger]),
        ("/api/hrm/employments/{id:guid}/leave-balances", [Leave.Ledger]),
        ("/api/hrm/employments/{id:guid}/leave-ledger", [Leave.Ledger]),
        ("/api/hrm/employments/{id:guid}/leave-transfer", [Leave.Ledger]),
        ("/api/hrm/employments/{id:guid}/leave-recompute", [Leave.Ledger]),

        // A letter states the person's job title by design, for whoever the letter is made for.
        ("/api/hrm/letters", [new("hrm.employment_assignments", "title")]),

        // The person's own job on the phone's start page, by design: title, unit and grade.
        ("/api/hrm/me/profile/summary", [new("hrm.employment_assignments", "title", "position_id", "grade_id", "org_unit_id", "branch_id", "location_id", "manager_employment_id")]),
    ];

    private static class Leave
    {
        public static readonly PlainTable Requests = new("hrm.leave_requests");
        public static readonly PlainTable Days = new("hrm.leave_request_days");
        public static readonly PlainTable Ledger = new("hrm.leave_ledger");
    }

    /// <summary>Marks the addresses of the list when the endpoints are built, whichever file maps them.</summary>
    public static void MarkHrmPlainTables(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        ((IEndpointConventionBuilder)group).Finally(builder =>
        {
            if (builder is RouteEndpointBuilder { RoutePattern.RawText: { } route } && Of(route) is { Count: > 0 } tables)
            {
                builder.Metadata.Add(new PlainTablesMetadata(tables));
            }
        });
    }

    public static IReadOnlyList<PlainTable> Of(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return [.. All.Where(p => route == p.Path || route.StartsWith(p.Path + "/", StringComparison.Ordinal)).SelectMany(p => p.Tables).Distinct()];
    }
}
