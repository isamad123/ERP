using Erp.Kernel.Application.Itg;

namespace Erp.UnitTests.Itg;

/// <summary>What never leaves through a file exchange (S1.74d4; FR-ADM-INT-05, R-2573, review M4): everything the copy of all data keeps in, and nothing by exception.</summary>
public sealed class OutgoingListRulesTests
{
    [Theory]
    [InlineData("ntf.outbound_messages")] // the text of every e-mail
    [InlineData("ntf.in_app_items")]
    [InlineData("iam.maker_checker_requests")]
    [InlineData("cfg.form_drafts")]
    [InlineData("iam.sessions")]
    [InlineData("hrm.cases")]
    [InlineData("hrm.survey_responses")]
    [InlineData("hrm.outbox_messages")]
    [InlineData("job.runs")]
    [InlineData("doc.files")] // some rows are kept in, so the whole list is
    [InlineData("wf.workflow_instances")]
    [InlineData("hrm.separations")]
    [InlineData("hrm.employee_letters")]
    [InlineData("hrm.early_salary_releases")] // its amounts follow the salary rules of the pay results
    [InlineData("hrm.early_salary_transactions")]
    [InlineData("hrm.a_table_nobody_reviewed")]
    public void FR_ADM_INT_05_a_list_the_copy_keeps_in_never_leaves(string table) => Assert.NotNull(OutgoingListRules.ListKeptIn(table, isTable: true));

    [Theory]
    [InlineData("aud.changes")]
    [InlineData("hrm.location_points")]
    [InlineData("hrm.attendance_sites_geo")]
    [InlineData("hrm.trail_day")]
    public void FR_ADM_INT_05_a_built_list_of_positions_or_of_the_audit_log_never_leaves(string code) => Assert.NotNull(OutgoingListRules.ListKeptIn(code, isTable: false));

    [Theory]
    [InlineData("org.branches", true)]
    [InlineData("ntf.subscriptions", true)]
    [InlineData("hrm.pay_groups", true)]
    [InlineData("iam.users", false)]
    [InlineData("hrm.rpt_hr_headcount", false)]
    public void FR_ADM_INT_05_ordinary_lists_and_reports_may_leave(string code, bool isTable) => Assert.Null(OutgoingListRules.ListKeptIn(code, isTable));

    [Theory]
    [InlineData("itg.webhook_deliveries", "payload")]
    [InlineData("wf.workflow_tasks", "comment")]
    [InlineData("hrm.id_cards", "verify_code")]
    [InlineData("hrm.attendance_events", "distance_band")]
    [InlineData("hrm.attendance_exceptions", "distance_m")]
    [InlineData("hrm.headcount_plans", "budget_amount")]
    [InlineData("hrm.assets", "serial")]
    public void FR_ADM_INT_05_a_column_the_copy_keeps_in_or_gives_only_with_a_further_right_never_leaves(string table, string column) => Assert.True(OutgoingListRules.ColumnKeptIn(table, column));

    [Fact]
    public void FR_ADM_INT_05_an_ordinary_column_may_leave()
    {
        Assert.False(OutgoingListRules.ColumnKeptIn("org.branches", "code"));
        Assert.False(OutgoingListRules.ColumnKeptIn("org.branches", "custom"));
    }
}
