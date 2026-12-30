using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Kernel.Contracts.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api;

/// <summary>
/// The HR addresses that show fields of a table as they are stored, without asking the table's field rules (R-3190): the product gives none of those fields a class, so nothing had to be asked. A customer may
/// class them; a phone then passes the check of pay before such an address, and for every caller who may not read the field the address leaves it out, with the figures worked out from it (R-3202): the names
/// below say how the answer calls them. <b>A page that starts to ask the field rules (<c>IFieldAccess</c>) for a table leaves this list</b>; a new one that shows
/// a figure without asking them comes on it (test <c>PlainFigureTests</c>).
/// </summary>
public static class PlainTables
{
    /// <summary>One address: its start (whole segments) and the tables it shows plainly.</summary>
    /// <param name="Path">The start of the address.</param>
    /// <param name="Tables">The tables, with the names that show their fields.</param>
    public sealed record Page(string Path, params PlainTable[] Tables)
    {
        /// <summary>Shown by design: the caller's own records (as their own pay), or a letter that states the title. The browser leaves nothing out.</summary>
        public bool ByDesign { get; init; }

        /// <summary>The table whose records are shown by design to the person they are about (R-3251).</summary>
        public string? Own { get; init; }

        /// <summary>The table of the record in the address, whose own rules then decide.</summary>
        public string? Record { get; init; }
    }

    private static readonly PlainTable Assignments = new("hrm.employment_assignments")
    {
        Names = Names(("fte", ["filledFte", "vacantFte", "overFte"]), ("grade_id", ["gradeCode", "gradeName"])),
    };

    private static readonly PlainTable Positions = new("hrm.positions")
    {
        Names = Names(("budgeted_fte", ["vacantFte", "overFte"]), ("grade_id", ["gradeCode", "gradeName"])),
    };

    /// <summary>The columns of a post and of the people in it whose rules the chart, the strength report and the list of holders ask themselves (<c>JobFigures</c>).</summary>
    private static readonly string[] AskedOfJob = ["fte", "title", "grade_id"], AskedOfPost = ["budgeted_fte", "title", "grade_id"];

    /// <summary>The start of the address (whole segments), the tables it shows plainly and the names their fields have there.</summary>
    public static IReadOnlyList<Page> Pages { get; } =
    [
        // Posts and who holds them: the working share of a person, the budget of a post, and the sums of both.
        new("/api/hrm/org-chart", Assignments with { Asked = AskedOfJob }, Positions with { Asked = AskedOfPost }),
        new("/api/hrm/strength-report", Assignments with { Asked = AskedOfJob }, Positions with { Asked = AskedOfPost }, new PlainTable("hrm.headcount_budgets") { Asked = ["sanctioned_count", "grade_id"] }),
        new("/api/hrm/positions", Assignments with { Asked = AskedOfJob }, Positions) { Record = "hrm.positions" },
        new("/api/hrm/jobs", Positions, new PlainTable("hrm.jobs"), new PlainTable("hrm.job_versions")),
        new("/api/hrm/restructures", Assignments with { Names = Names(("fte", ["filledBefore", "filledAfter", "overBudget"])) },
            Positions with { Names = Names(("budgeted_fte", ["budgetBefore", "budgetAfter", "overBudget", "remainingFte"])) }, new PlainTable("hrm.restructure_steps")),
        new("/api/hrm/bulk-updates", Assignments, new PlainTable("hrm.bulk_updates") { Names = Names(("new_value", ["value"])) }),
        new("/api/hrm/recruitment/requisitions", Assignments with { Names = Names(("fte", ["filled"])) }, Positions with { Names = Names(("budgeted_fte", ["budget"])) }, new PlainTable("hrm.requisitions") { Names = Names(("budget_check", ["check"]), ("headcount", ["asked"])), WorkedOut = ["budget_check"] }, RequisitionCosts, Scores.Tables[0], Scores.Tables[1], Scores.Tables[2])
        {
            Record = "hrm.requisitions",
        },
        new("/api/hrm/recruitment/reports", RequisitionCosts),

        // What an applicant scored.
        new("/api/hrm/recruitment/applications", Scores.Tables),
        new("/api/hrm/recruitment/scorecards", Scores.Tables),
        new("/api/hrm/recruitment/my/scorecards", Scores.Tables),
        new("/api/hrm/recruitment/assessments", Scores.Tables),
        new("/api/hrm/recruitment/postings", Scores.Tables),
        new("/api/hrm/planning/headcount-plans", new PlainTable("hrm.headcount_plans"), new PlainTable("hrm.headcount_plan_lines") { Names = Names(("planned_headcount", ["difference"])) }) { Record = "hrm.headcount_plans" },

        // What a course costs, and what it was to a person.
        new("/api/hrm/learning",
            new PlainTable("hrm.courses") { Names = Names(("cost_per_participant", ["cost", "actual", "amount", "remaining", "committed"]), ("duration_hours", ["hours"])) },
            new PlainTable("hrm.course_sessions"),
            new PlainTable("hrm.session_enrollments") { Names = Names(("cost_amount", ["cost", "actual", "amount", "remaining", "committed"]), ("assessment_score", ["score"])) },
            new PlainTable("hrm.learning_records")),

        // The times and minutes of a shift, in the answers of the pages that write one.
        new("/api/hrm/shifts", new PlainTable("hrm.shifts")) { Record = "hrm.shifts" },

        // Rates and tables of the company or the law.
        new("/api/hrm/pay/tax/tables", new PlainTable("hrm.statutory_tables"), new PlainTable("hrm.statutory_table_rows")),
        new("/api/hrm/pay/tax/classes", new PlainTable("hrm.taxpayer_class_records", "threshold")),
        new("/api/hrm/pay-periods", new PlainTable("hrm.pay_period_rates"), new PlainTable("hrm.exchange_rates")),
        new("/api/hrm/company-funds", new PlainTable("hrm.company_contributions") { WorkedOut = ["rate", "liability", "distributed", "undistributed"], Names = Names(("base_amount", ["steps"]), ("rate", ["steps"]), ("liability", ["steps"]), ("distributed", ["steps"]), ("undistributed", ["steps"])) },
            new PlainTable("hrm.company_contribution_shares")) { Record = "hrm.company_contributions" },

        new("/api/hrm/parallel-runs", new PlainTable("hrm.parallel_runs", "tolerance_percent")) { Record = "hrm.parallel_runs" },
        new("/api/hrm/loans", Interest) { Record = "hrm.loans" },
        new("/api/hrm/loan-reports", Interest),

        // Weights and progress of goals.
        new("/api/hrm/performance/goals", Goals.Of, Goals.Updates),
        new("/api/hrm/performance/my", Goals.Of, Goals.Updates),
        new("/api/hrm/performance/cycles/{id:guid}/goal-tree", Goals.Of, Goals.Updates),

        // Leave in days and hours.
        new("/api/hrm/leave-requests", LeaveNames.Requests, LeaveNames.Days, LeaveNames.Ledger) { Record = "hrm.leave_requests", Own = "hrm.leave_requests" },
        new("/api/hrm/leave-requests/{id:guid}/coverage", LeaveNames.Requests, LeaveNames.Days), // the leave of the team, not one's own
        new("/api/hrm/leave-ledger", LeaveNames.Ledger),
        new("/api/hrm/leave/reports", LeaveNames.Requests, LeaveNames.Days, LeaveNames.Ledger),
        new("/api/hrm/attendance/adjustments", LeaveNames.Days, LeaveNames.Ledger),
        new("/api/hrm/leave-calendar", LeaveNames.Requests, LeaveNames.Days),
        new("/api/hrm/me/leave", LeaveNames.Requests, LeaveNames.Days, LeaveNames.Ledger) { ByDesign = true },
        new("/api/hrm/my/leave-balances", LeaveNames.Ledger) { ByDesign = true },
        new("/api/hrm/employments/{id:guid}/leave-balances", LeaveNames.Ledger),
        new("/api/hrm/employments/{id:guid}/leave-ledger", LeaveNames.Ledger),
        new("/api/hrm/employments/{id:guid}/leave-transfer", LeaveNames.Ledger),
        new("/api/hrm/employments/{id:guid}/leave-recompute", LeaveNames.Ledger),

        // A letter states the person's job title by design, for whoever the letter is made for.
        new("/api/hrm/letters", new PlainTable("hrm.employment_assignments", "title")) { ByDesign = true },

        // The person's own job on the phone's start page, by design: title, unit and grade.
        new("/api/hrm/me/profile/summary", new PlainTable("hrm.employment_assignments", "title", "position_id", "grade_id", "org_unit_id", "branch_id", "location_id", "manager_employment_id")) { ByDesign = true },
    ];

    private static PlainTable RequisitionCosts => RequisitionCostNames.Table;

    private static class Scores
    {
        /// <summary>A scorecard has no read right of its own: whoever may read all cards, else the interviewer who fills one in.</summary>
        private static readonly (string Scope, string[] Permissions)? Cards = ("hrm.applications", [RecruitmentPermissions.ScorecardsReadAll, RecruitmentPermissions.ScorecardsSubmit]);

        public static readonly PlainTable[] Tables =
        [
            new("hrm.assessments", "score", "max_score"),
            new("hrm.scorecards", "overall") { Names = Names(("overall", ["average", "spread", "byCompetency", "scoreSummary"])), WorkedOut = ["overall"], ReadWith = Cards },
            new("hrm.scorecard_scores", "rating") { Names = Names(("rating", ["overall", "average", "spread", "byCompetency", "scoreSummary"])), WorkedOut = ["rating"], ReadWith = Cards },
        ];
    }

    private static PlainTable Interest => new("hrm.loans", "interest_rate") { Names = Names(("interest_rate", ["annualInterestPercent"])) };

    private static class Goals
    {
        public static readonly PlainTable Of = new("hrm.goals") { Names = Names(("progress_pct", ["progress"])), WorkedOut = ["progress_pct"] };
        public static readonly PlainTable Updates = new("hrm.goal_updates") { Names = Names(("progress_pct", ["progress"])) };
    }

    private static Dictionary<string, string[]> Names(params (string Column, string[] Shown)[] names) => names.ToDictionary(n => n.Column, n => n.Shown, StringComparer.Ordinal);

    /// <summary>Marks the addresses of the list when the endpoints are built, whichever file maps them.</summary>
    public static void MarkHrmPlainTables(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        ((IEndpointConventionBuilder)group).Finally(builder =>
        {
            if (builder is RouteEndpointBuilder { RoutePattern.RawText: { } route } && Of(route) is { } page)
            {
                builder.Metadata.Add(new PlainTablesMetadata(page.Tables) { ByDesign = page.ByDesign, Own = page.Own, Record = page.Record });
            }
        });
    }

    /// <summary>The page an address belongs to, or null: the longest start decides.</summary>
    public static Page? Of(string route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return Pages.Where(p => route == p.Path || route.StartsWith(p.Path + "/", StringComparison.Ordinal)).MaxBy(p => p.Path.Length);
    }
}
