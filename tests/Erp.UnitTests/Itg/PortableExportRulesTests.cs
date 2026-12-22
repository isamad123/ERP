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
    public void FR_ADM_DAT_09_secrets_hashes_and_positions_are_never_exported(string table, string column) =>
        Assert.NotNull(PortableExportRules.ColumnOmitted(table, column));

    [Theory]
    [InlineData("iam.users", "username")]
    [InlineData("hrm.employee_bank_accounts", "account_number")]
    [InlineData("hrm.person_identifiers", "value")]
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
    public void FR_ADM_DAT_09_protected_tables_are_left_out(string table) => Assert.NotNull(PortableExportRules.TableOmitted(table));

    [Theory]
    [InlineData("wf.workflow_instances")]
    [InlineData("wf.workflow_tasks")]
    [InlineData("wf.workflow_history")]
    [InlineData("doc.files")]
    [InlineData("hrm.survey_responses")]
    [InlineData("hrm.poll_votes")]
    [InlineData("hrm.form_responses")]
    public void FR_ADM_DAT_09_confidential_and_anonymous_rows_are_filtered(string table) => Assert.NotNull(PortableExportRules.RowFilter(table));
}
