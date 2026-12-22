using System.Text.RegularExpressions;

namespace Erp.Kernel.Application.Itg;

/// <summary>
/// What a portable tenant export leaves out (slice S1.74b2, R-1518 as amended by R-1600 to R-1603). Everything else of the business schemas is included. Left out: the audit chain, job
/// and migration machinery, everything that lets somebody sign in or hold a key, drafts and pending approvals, and the records whose confidentiality or anonymity another rule protects
/// (employee-relations cases, who rated a peer or 360 review, held anonymous votes and answers, location positions).
/// </summary>
public static partial class PortableExportRules
{
    /// <summary>Schemas read. <c>aud</c>, <c>job</c> and <c>meta</c> are never read.</summary>
    public static readonly IReadOnlyList<string> Schemas = ["org", "iam", "cfg", "ref", "wf", "doc", "ntf", "itg", "hrm"];

    public const string Security = "security";
    public const string Confidential = "confidential";
    public const string Anonymous = "anonymous";
    public const string Location = "location";
    public const string Machinery = "machinery";

    /// <summary>The requester's own field security or data scope does not let them read it (R-1604).</summary>
    public const string NotReadable = "not_readable_by_requester";

    /// <summary>Every <c>bytea</c> column that is not left out holds a value sealed with the customer's key under this purpose (the product's convention; a column that does not open stops the export).</summary>
    public static string Purpose(string table, string column) => $"{table}.{column}";

    private static readonly Dictionary<string, string> Tables = new(StringComparer.Ordinal)
    {
        ["iam.user_credentials"] = Security, ["iam.password_history"] = Security, ["iam.mfa_devices"] = Security, ["iam.mfa_recovery_codes"] = Security, ["iam.sessions"] = Security,
        ["iam.login_attempts"] = Security, ["iam.one_time_tokens"] = Security, ["iam.trusted_devices"] = Security, ["iam.field_key_hosts"] = Security,
        ["ntf.push_tokens"] = Security, ["ntf.outbound_messages"] = Security, ["hrm.payslip_passwords"] = Security, ["hrm.candidate_verifications"] = Security, ["hrm.public_rate_windows"] = Machinery,
        ["iam.maker_checker_requests"] = Machinery, ["cfg.form_drafts"] = Machinery, ["ntf.in_app_items"] = Machinery, ["itg.client_actions"] = Machinery, ["itg.upload_sessions"] = Machinery,
        ["itg.portable_exports"] = Machinery, ["wf.outbox_messages"] = Machinery, ["wf.inbox_messages"] = Machinery,
        ["hrm.case_members"] = Confidential, ["hrm.case_notes"] = Confidential, ["hrm.case_stage_log"] = Confidential, ["hrm.case_actions"] = Confidential, ["hrm.case_exports"] = Confidential,
        ["hrm.cases"] = Confidential, ["hrm.case_anonymous_reporters"] = Anonymous, ["hrm.review_assignments"] = Anonymous, ["hrm.survey_holds"] = Anonymous, ["hrm.poll_holds"] = Anonymous,
    };

    private static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["hrm.location_evidence.position"] = Location, ["hrm.location_evidence.grid_cell"] = Location,
    };

    /// <summary>Rows left out of an included table: a condition of rows to keep (server text only, never request input).</summary>
    private static readonly Dictionary<string, (string Keep, string Reason)> Rows = new(StringComparer.Ordinal)
    {
        ["hrm.form_responses"] = ("context_type <> 'review'", Anonymous),
        ["doc.files"] = ("owner_type not like 'hrm.case%' and owner_type <> 'itg.portable_exports'", Confidential),
        ["wf.workflow_instances"] = ("document_type <> 'hrm.case_decision'", Confidential),
        ["wf.workflow_tasks"] = ("instance_id not in (select id from wf.workflow_instances where document_type = 'hrm.case_decision')", Confidential),
        ["wf.workflow_history"] = ("instance_id not in (select id from wf.workflow_instances where document_type = 'hrm.case_decision')", Confidential),
        ["hrm.survey_responses"] = ("survey_id not in (select id from hrm.surveys where anonymous)", Anonymous),
        ["hrm.poll_votes"] = ("poll_id not in (select id from hrm.polls where anonymous)", Anonymous),
    };

    /// <summary>The reason this table is left out, or null when it is exported.</summary>
    public static string? TableOmitted(string table) => Tables.GetValueOrDefault(table);

    /// <summary>The reason this column is left out, or null. A secret-bearing name is always left out, whatever its type.</summary>
    public static string? ColumnOmitted(string table, string column) =>
        Columns.TryGetValue($"{table}.{column}", out var reason) ? reason : SecretName().IsMatch(column) ? Security : null;

    public static (string Keep, string Reason)? RowFilter(string table) => Rows.TryGetValue(table, out var f) ? f : null;

    /// <summary>Tables written as JSON under <c>configuration/</c> (settings, option lists, roles, packs).</summary>
    public static bool IsConfiguration(string table) =>
        table.StartsWith("cfg.", StringComparison.Ordinal) || table is "iam.roles" or "iam.role_permissions" or "iam.role_data_scopes" or "iam.data_scopes" or "iam.field_policies" or "iam.permissions";

    [GeneratedRegex("(^|_)(password|secret|token|salt|credential|credentials|signature)($|_)|hash|hmac|wrapped_key|install_id")]
    private static partial Regex SecretName();
}
