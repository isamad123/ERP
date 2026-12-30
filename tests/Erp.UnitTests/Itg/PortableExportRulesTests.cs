using Erp.Kernel.Application.Itg;

namespace Erp.UnitTests.Itg;

/// <summary>What a portable export leaves out (slice S1.74b2, R-1600 to R-1603).</summary>
public sealed class PortableExportRulesTests
{
    [Theory]
    [InlineData("iam.api_clients", "secret_hash")]
    [InlineData("iam.api_clients", "previous_secret_hash")]
    [InlineData("iam.devices", "install_id_hash")]
    [InlineData("hrm.candidate_accounts", "credential")]
    [InlineData("itg.connectors", "credentials_ref")]
    [InlineData("itg.webhook_endpoints", "secret_ref")]
    [InlineData("hrm.employee_bank_accounts", "iban_hmac")]
    [InlineData("hrm.offers", "token_hash")]
    [InlineData("hrm.location_evidence", "position")]
    [InlineData("hrm.location_evidence", "distance_m")]
    [InlineData("hrm.id_cards", "verify_code")]
    [InlineData("iam.support_grant_mirrors", "instruction")]
    [InlineData("wf.workflow_instances", "context")]
    public void FR_ADM_DAT_09_secrets_hashes_and_positions_are_never_exported(string table, string column) =>
        Assert.NotNull(PortableExportRules.ColumnOmitted(table, column));

    [Theory]
    [InlineData("iam.users", "username")]
    [InlineData("hrm.employee_bank_accounts", "account_number")]
    [InlineData("hrm.person_identifiers", "value")]
    [InlineData("hrm.task_submissions", "signature_file_id")]
    [InlineData("hrm.leave_types", "color_token")]
    public void FR_ADM_DAT_09_business_values_are_exported(string table, string column) =>
        Assert.Null(PortableExportRules.ColumnOmitted(table, column));

    [Theory]
    [InlineData("iam.sessions")]
    [InlineData("iam.mfa_devices")]
    [InlineData("hrm.cases")]
    [InlineData("hrm.case_notes")]
    [InlineData("hrm.review_assignments")]
    [InlineData("hrm.survey_holds")]
    [InlineData("hrm.poll_holds")]
    [InlineData("wf.outbox_messages")]
    [InlineData("hrm.outbox_messages")]
    [InlineData("iam.inbox_messages")]
    [InlineData("iam.devices")]
    [InlineData("hrm.survey_responses")]
    [InlineData("hrm.poll_votes")]
    [InlineData("hrm.a_table_nobody_reviewed")]
    public void FR_ADM_DAT_09_protected_tables_are_left_out(string table) => Assert.NotNull(PortableExportRules.TableOmitted(table));

    [Theory]
    [InlineData("wf.workflow_instances")]
    [InlineData("wf.workflow_tasks")]
    [InlineData("wf.workflow_history")]
    [InlineData("doc.files")]
    [InlineData("hrm.feedback_entries")]
    [InlineData("hrm.task_activity")]
    [InlineData("hrm.helpdesk_messages")]
    [InlineData("hrm.scorecards")]
    [InlineData("hrm.form_responses")]
    public void FR_ADM_DAT_09_confidential_and_anonymous_rows_are_filtered(string table) => Assert.NotNull(PortableExportRules.RowFilter(table));

    [Fact]
    public void S171c_R_1742_exit_answers_and_the_leavers_notes_for_HR_stay_out_of_the_portable_export()
    {
        Assert.Equal("context_type not in ('review', 'exit')", PortableExportRules.RowFilter("hrm.form_responses")!.Value.Keep);
        Assert.Equal("status in ('accepted', 'completed')", PortableExportRules.RowFilter("hrm.separations")!.Value.Keep);
        Assert.Equal(["hrm.separations.exit_data"], PortableExportRules.FurtherPermissions("hrm.checklist_items.notes")!);
    }

    [Theory]
    [InlineData("contract 2031.PDF", "-contract_2031.PDF")]
    [InlineData("../../etc/passwd", "-etc_passwd")]
    [InlineData("شناختی کارڈ.pdf", "-شناختی_کارڈ.pdf")]
    [InlineData("a:b*c?.docx", "-a_b_c.docx")]
    [InlineData("...", "")]
    public void G19_R_3370_a_file_gets_a_name_every_system_can_write_inside_its_own_folder(string name, string expected)
    {
        var (owner, file) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal($"files/hrm.tasks/{owner:D}/{file:N}{expected}", PortableExportRules.FilePath("hrm.tasks", owner, file, name));
        Assert.True(PortableExportRules.FilePath("hrm.tasks", owner, file, new string('x', 250) + ".pdf").Length < 160);
    }

    [Fact]
    public void G19_R_3370_a_kind_of_file_nobody_decided_about_stays_out()
    {
        Assert.Equal(PortableExportRules.Unreviewed, PortableExportRules.FileOmitted("hrm.brand_new"));
        Assert.Equal(PortableExportRules.Confidential, PortableExportRules.FileOmitted("hrm.case_notes"));
        Assert.Null(PortableExportRules.FileOmitted("hrm.employee_documents"));
    }
}
