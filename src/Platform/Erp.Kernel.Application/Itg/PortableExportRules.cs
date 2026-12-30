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

    /// <summary>No permission of the product opens this table, so it is in nobody's copy, whatever roles the requester holds (S1.74d4, review S1.74d3 L9).</summary>
    public const string NoPermission = "no_permission";

    /// <summary>A sealed value with no reviewed reveal right: nobody takes it out in this copy.</summary>
    public const string Sealed = "sealed";

    /// <summary>A table nobody has decided about yet: left out until it is on the reviewed list.</summary>
    public const string Unreviewed = "not_reviewed";

    /// <summary>Workflow text that repeats values of the record behind the document, which the field rules of that record guard.</summary>
    public const string CopiedValues = "copied_values";

    /// <summary>
    /// A resource with no <c>read</c> permission of its own: the permission (held for every row) that lets the requester read it. A table that is in neither
    /// this list nor has <c>&lt;table&gt;.read</c> is left out whole (fail closed, R-1604).
    /// </summary>
    private static readonly Dictionary<string, string> GovernedBy = new(StringComparer.Ordinal)
    {
        ["itg.file_exchanges"] = "itg.file_exchanges.manage", ["hrm.announcement_audience"] = "hrm.announcements.read", ["hrm.application_answers"] = "hrm.applications.read", ["hrm.application_files"] = "hrm.applications.read",
        ["hrm.application_stage_history"] = "hrm.applications.read", ["hrm.asset_issues"] = "hrm.assets.manage", ["hrm.asset_returns"] = "hrm.assets.manage",
        ["hrm.asset_types"] = "hrm.assets.manage", ["hrm.assets"] = "hrm.assets.manage", ["hrm.consumable_entitlements"] = "hrm.assets.manage", ["hrm.consumable_issues"] = "hrm.assets.manage",
        ["hrm.attendance_month_totals"] = "hrm.attendance_days.read", ["hrm.calibration_adjustments"] = "hrm.calibration_adjustments.manage",
        ["hrm.candidate_accounts"] = "hrm.candidates.read", ["hrm.candidate_consents"] = "hrm.candidates.read", ["hrm.case_types"] = "hrm.case_types.manage",
        ["hrm.checklist_template_items"] = "hrm.checklist_templates.read", ["hrm.expiry_reminders"] = "hrm.employee_documents.read", ["hrm.feedback_entries"] = "hrm.feedback_entries.read_team",
        ["hrm.field_journey_members"] = "hrm.field_journeys.manage", ["hrm.field_journeys"] = "hrm.field_journeys.manage", ["hrm.field_journey_days"] = "hrm.field_journeys.manage", ["hrm.field_journey_day_people"] = "hrm.field_journeys.manage",
        ["hrm.helpdesk_canned"] = "hrm.helpdesk.manage", ["hrm.helpdesk_categories"] = "hrm.helpdesk.manage", ["hrm.helpdesk_queue_members"] = "hrm.helpdesk.manage",
        ["hrm.helpdesk_queues"] = "hrm.helpdesk.manage", ["hrm.improvement_plan_items"] = "hrm.improvement_plans.manage", ["hrm.improvement_plans"] = "hrm.improvement_plans.manage",
        ["hrm.interview_panel"] = "hrm.interviews.read", ["hrm.kb_article_versions"] = "hrm.kb.manage", ["hrm.kb_articles"] = "hrm.kb.manage", 
        ["hrm.location_acknowledgements"] = "hrm.location_notices.manage", ["hrm.location_use_acknowledgements"] = "hrm.location_purposes.manage",
        ["hrm.offer_lines"] = "hrm.offers.read_amounts", ["hrm.payslip_deliveries"] = "hrm.pay.payslip.read_all", ["hrm.payslips"] = "hrm.pay.payslip.read_all",
        ["hrm.policy_acknowledgements"] = "hrm.policy_publications.read", ["hrm.policy_audience"] = "hrm.policy_publications.read", 
        ["hrm.poll_votes"] = "hrm.polls.manage", ["hrm.polls"] = "hrm.polls.manage", ["hrm.reference_checks"] = "hrm.reference_checks.read_result",
        ["hrm.requisition_costs"] = "hrm.requisition_costs.manage", ["hrm.requisition_hires"] = "hrm.requisitions.read", ["hrm.scorecard_scores"] = "hrm.scorecards.read_all",
        ["hrm.scorecards"] = "hrm.scorecards.read_all", ["hrm.survey_responses"] = "hrm.surveys.results", ["hrm.surveys"] = "hrm.surveys.manage",
        ["hrm.talent_placements"] = "hrm.talent_placements.manage", ["hrm.talent_pool_members"] = "hrm.talent_pools.read", ["hrm.task_activity"] = "hrm.tasks.read",
        ["hrm.task_assignees"] = "hrm.tasks.read", ["hrm.task_checkpoints"] = "hrm.tasks.read", ["hrm.task_recurrence_runs"] = "hrm.task_templates.manage", ["hrm.task_recurrences"] = "hrm.task_templates.manage", ["hrm.task_reminders"] = "hrm.tasks.read", ["hrm.task_submissions"] = "hrm.tasks.read",
        // S1.81b (CR-199 Part B): who may be recorded with the right to assign; the rules, notices and answers with the right to configure.
        ["hrm.trail_assignments"] = "hrm.trails.assign", ["hrm.trail_assignment_members"] = "hrm.trails.assign", ["hrm.trail_protected_members"] = "hrm.trails.configure",
        ["hrm.trail_policies"] = "hrm.trails.configure", ["hrm.trail_notices"] = "hrm.trails.configure", ["hrm.trail_acknowledgements"] = "hrm.trails.configure",
        ["hrm.trail_use_acknowledgements"] = "hrm.trails.configure",
        // S1.90 (R-2735): weeks and entries are read with the right to read sent weeks; who may book on a project with the right to read projects.
        ["hrm.timesheet_entries"] = "hrm.timesheets.read", ["hrm.timesheet_project_members"] = "hrm.timesheet_projects.read",
        ["hrm.task_templates"] = "hrm.task_templates.manage", ["hrm.task_types"] = "hrm.task_types.manage",
        ["hrm.headcount_plan_lines"] = "hrm.headcount_plans.read", ["iam.sod_rules"] = "iam.sod.read", ["iam.sod_findings"] = "iam.sod.read", ["iam.support_grant_mirrors"] = "iam.support_grants.read",
        ["iam.user_group_members"] = "iam.user_groups.read", ["iam.role_permissions"] = "iam.roles.read", ["iam.role_data_scopes"] = "iam.roles.read",
        ["cfg.status_model_rules"] = "cfg.status_models.read",
        // S1.74d4 (review L6): company data the product already shows to the holder of this one right. What a requester wrote after closing a ticket (the comment of a rating) is shown to nobody and stays sealed.
        ["hrm.helpdesk_tickets"] = "hrm.helpdesk.manage", ["hrm.helpdesk_messages"] = "hrm.helpdesk.manage", ["hrm.helpdesk_ticket_links"] = "hrm.helpdesk.manage", ["hrm.helpdesk_ratings"] = "hrm.helpdesk.manage",
        ["hrm.resources"] = "hrm.assets.manage", ["hrm.resource_assignments"] = "hrm.assets.manage",
        ["iam.security_alert_rules"] = "iam.security_alerts.read", ["iam.api_client_usage"] = "iam.api_clients.read", ["itg.accounting_event_exports"] = "itg.accounting_events.read",
        // S1.82b follow-up (review #436 L10, R-2620): early salary amounts are read with the right of the early-releases list.
        ["hrm.early_salary_releases"] = "hrm.pay.results.read", ["hrm.early_salary_transactions"] = "hrm.pay.results.read",
        // G19 (R-3371): the right that shows every section of a filled-in form on its page too. Reviews and exit interviews stay out by the row rule below.
        ["hrm.form_responses"] = "hrm.form_definitions.design",
    };

    /// <summary>Set-up tables with no resource of their own and nothing about a person's life in them: the export permission is enough.</summary>
    private static readonly HashSet<string> Open = new(StringComparer.Ordinal)
    {
        "ref.countries", "ref.currencies", "cfg.settings", "cfg.feature_flags", "cfg.numbering_counters", "cfg.config_versions",
    };

    public static bool IsOpen(string table) => Open.Contains(table);

    /// <summary>The permission that governs a resource without its own <c>read</c>, or null.</summary>
    public static string? Governing(string table) => GovernedBy.GetValueOrDefault(table);

    /// <summary>
    /// A table whose screen reads its amounts under the salary rules of another resource (R-2620): beside its own permission and field rules, the requester must read
    /// that resource's salary class for every row, or the table is left out whole.
    /// </summary>
    public static string? SalaryAlsoOf(string table) => table is "hrm.early_salary_releases" or "hrm.early_salary_transactions" ? "hrm.pay_results" : null;

    /// <summary>A table with no resource at all that holds restricted pay: the permission needed, and the salary-class resource the requester must also read.</summary>
    public static (string Permission, string SalaryOf)? PayTable(string table) => table == "hrm.pay_traces" ? ("hrm.pay.trace.read", "hrm.pay_results") : null;

    /// <summary>Sealed or masked numbers that leave only with the matching reveal right, held for every row (R-1604).</summary>
    private static readonly Dictionary<string, string> Reveal = new(StringComparer.Ordinal)
    {
        ["hrm.person_identifiers.value"] = "hrm.person_identifiers.reveal", ["hrm.person_relations.identifier"] = "hrm.person_identifiers.reveal",
        ["hrm.candidates.national_id"] = "hrm.candidates.reveal_id", ["hrm.employee_bank_accounts.account_number"] = "hrm.employee_bank_accounts.reveal",
        ["hrm.employee_bank_accounts.iban"] = "hrm.employee_bank_accounts.reveal", ["hrm.payment_lines.account_number"] = "hrm.payment_lines.reveal",
        ["hrm.payment_lines.iban"] = "hrm.payment_lines.reveal", ["hrm.employment_statutory_registrations.registration_no"] = "hrm.employment_statutory_registrations.reveal",
        ["hrm.assets.serial"] = "hrm.assets.read_value", ["hrm.helpdesk_messages.body"] = "hrm.helpdesk.manage",
    };

    public static string? RevealPermission(string column) => Reveal.GetValueOrDefault(column);

    /// <summary>Every <c>bytea</c> column that is not left out holds a value sealed with the customer's key under this purpose (the product's convention; a column that does not open stops the export).</summary>
    public static string Purpose(string table, string column) => $"{table}.{column}";

    private static readonly Dictionary<string, string> Tables = new(StringComparer.Ordinal)
    {
        // Who took part in an anonymous survey, poll or article vote: the product shows counts only (second re-review N2).
        ["hrm.survey_invites"] = Anonymous, ["hrm.poll_receipts"] = Anonymous, ["hrm.kb_votes"] = Anonymous,
        // S1.81b (R-1943, R-1944): a trail leaves only as the held export of one person's one day for a named case.
        ["hrm.trail_points"] = Location, ["hrm.trail_sessions"] = Location, ["hrm.trail_gaps"] = Location,
        ["iam.user_credentials"] = Security, ["iam.password_history"] = Security, ["iam.mfa_devices"] = Security, ["iam.mfa_recovery_codes"] = Security, ["iam.sessions"] = Security,
        ["iam.login_attempts"] = Security, ["iam.one_time_tokens"] = Security, ["iam.trusted_devices"] = Security, ["iam.field_key_hosts"] = Security,
        ["ntf.push_tokens"] = Security, ["ntf.outbound_messages"] = Security, ["hrm.payslip_passwords"] = Security, ["hrm.kiosk_pins"] = Security, ["hrm.candidate_verifications"] = Security, ["hrm.public_rate_windows"] = Machinery,
        ["iam.maker_checker_requests"] = Machinery, ["cfg.form_drafts"] = Machinery, ["ntf.in_app_items"] = Machinery, ["itg.client_actions"] = Machinery, ["itg.upload_sessions"] = Machinery,
        ["itg.portable_exports"] = Machinery, ["itg.file_exchange_runs"] = Machinery, ["itg.connector_events"] = Machinery, ["iam.api_client_windows"] = Machinery, ["doc.print_jobs"] = Machinery, ["iam.devices"] = Security,
        ["hrm.case_members"] = Confidential, ["hrm.case_notes"] = Confidential, ["hrm.case_stage_log"] = Confidential, ["hrm.case_actions"] = Confidential, ["hrm.case_exports"] = Confidential,
        ["hrm.cases"] = Confidential, ["hrm.case_anonymous_reporters"] = Anonymous, ["hrm.survey_responses"] = Anonymous, ["hrm.poll_votes"] = Anonymous, ["hrm.review_assignments"] = Anonymous, ["hrm.survey_holds"] = Anonymous, ["hrm.poll_holds"] = Anonymous,
    };

    private static readonly Dictionary<string, string> Columns = new(StringComparer.Ordinal)
    {
        ["hrm.location_evidence.position"] = Location, ["hrm.location_evidence.grid_cell"] = Location, ["hrm.location_evidence.distance_m"] = Location,
        ["hrm.location_evidence.accuracy_m"] = Location, ["hrm.location_evidence.device_id"] = Location, ["hrm.location_evidence.device_time"] = Location,
        ["hrm.location_evidence.platform"] = Location, ["hrm.location_evidence.app_version"] = Location, ["hrm.location_evidence.risk_flags"] = Location,
        ["hrm.attendance_events.distance_band"] = Location, ["hrm.attendance_exceptions.distance_m"] = Location, ["hrm.tasks.assigned_point"] = Location, ["hrm.task_activity.details"] = Location,
        ["hrm.field_duty_assignments.area_point"] = Location,
        ["hrm.id_cards.verify_code"] = Security, ["iam.support_grant_mirrors.instruction"] = Security,
        // S1.93 (R-2844): older plans say how many records of a confidential category a person has.
        ["hrm.privacy_requests.plan"] = Confidential, ["hrm.privacy_requests.outcome"] = Confidential,
        ["itg.webhook_deliveries.payload"] = CopiedValues, ["wf.workflow_instances.context"] = CopiedValues, ["wf.workflow_instances.route_values"] = CopiedValues, ["wf.workflow_history.details"] = CopiedValues, ["wf.workflow_tasks.comment"] = CopiedValues,
    };

    /// <summary>
    /// Columns a service shows only with a further permission beside the table's own (second re-review N1). The requester must hold one of them for every row, whatever their field rules say.
    /// </summary>
    private static readonly Dictionary<string, string[]> Further = new(StringComparer.Ordinal)
    {
        ["hrm.separations.is_rehire_eligible"] = ["hrm.separations.exit_data"], ["hrm.separations.rehire_note"] = ["hrm.separations.exit_data"],
        ["hrm.checklist_items.notes"] = ["hrm.separations.exit_data"], // a leaver's note for HR about the exit interview (R-1755)
        ["hrm.offers.terms_text"] = ["hrm.offers.read_amounts"], ["hrm.assets.recovery_value"] = ["hrm.assets.read_value"],
        ["hrm.applications.score_summary"] = ["hrm.scorecards.read_all"],
        ["hrm.headcount_plans.budget_amount"] = ["hrm.headcount_plans.manage", "hrm.headcount_plans.approve"],
        ["hrm.headcount_plans.currency_code"] = ["hrm.headcount_plans.manage", "hrm.headcount_plans.approve"],
        ["hrm.headcount_plan_lines.line_budget"] = ["hrm.headcount_plans.manage", "hrm.headcount_plans.approve"],
    };

    /// <summary>The permissions of which one is needed for this column, or null.</summary>
    public static IReadOnlyList<string>? FurtherPermissions(string column) => Further.GetValueOrDefault(column);

    /// <summary>Ordinary data whose name merely looks secret.</summary>
    private static readonly HashSet<string> NotSecret = new(StringComparer.Ordinal)
    {
        "hrm.leave_types.color_token", "hrm.task_submissions.signature_file_id", "doc.generated_documents.is_password_protected", "cfg.pack_items.content_hash",
    };

    /// <summary>Rows left out of an included table: a condition of rows to keep (server text only, never request input).</summary>
    private static readonly Dictionary<string, (string Keep, string Reason)> Rows = new(StringComparer.Ordinal)
    {
        // Who rated a review stays anonymous; what a leaver answered in the exit form is for authorised HR people only (R-1742, R-1756).
        ["hrm.form_responses"] = ("context_type not in ('review', 'exit')", Confidential),
        // The same rule for everybody, the requester included: an exit that waits or was refused is nobody's record yet (R-1748, R-1756).
        ["hrm.separations"] = ("status in ('accepted', 'completed')", Confidential),
        ["doc.files"] = ("owner_type not like 'hrm.case%' and owner_type not in ('itg.portable_exports', 'doc.print_jobs', 'itg.file_exchange_runs')", Confidential),
        ["wf.workflow_instances"] = ("document_type <> 'hrm.case_decision'", Confidential),
        ["wf.workflow_tasks"] = ("instance_id not in (select id from wf.workflow_instances where document_type = 'hrm.case_decision')", Confidential),
        ["wf.workflow_history"] = ("instance_id not in (select id from wf.workflow_instances where document_type = 'hrm.case_decision')", Confidential),
        // Rows a service hides from readers of the table (review R1): the same rule for everybody, the stricter reading of it.
        ["hrm.feedback_entries"] = ("visibility = 'shared' or kind = 'recognition'", Confidential),
        // A requester never reads the internal notes on their own request (R-3479): the same rule for everybody.
        ["hrm.helpdesk_messages"] = ("kind <> 'internal'", Confidential),
        ["hrm.task_activity"] = ("visibility = 'all'", Confidential),
        // S1.90 (R-2732): a week that was not sent, or a correction given up, is seen by its person only.
        ["hrm.timesheets"] = ("status not in ('draft', 'cancelled')", Confidential),
        ["hrm.timesheet_entries"] = ("timesheet_id in (select id from hrm.timesheets where status not in ('draft', 'cancelled'))", Confidential),
        // A custom object may restrict its records to named roles (R-1718): only unrestricted, live records leave, the stricter reading (R-1251).
        ["cfg.custom_records"] = ("not is_deleted and object_id in (select id from cfg.custom_objects where read_roles = '[]'::jsonb)", Confidential),
        ["hrm.scorecards"] = ("status = 'submitted'", Confidential),
        ["hrm.scorecard_scores"] = ("scorecard_id in (select id from hrm.scorecards where status = 'submitted')", Confidential),
    };

    /// <summary>The reason this table is left out, or null when it is exported.</summary>
    public static string? TableOmitted(string table) =>
        table.EndsWith(".outbox_messages", StringComparison.Ordinal) || table.EndsWith(".inbox_messages", StringComparison.Ordinal) ? Machinery
        : Tables.GetValueOrDefault(table) ?? (IsReviewed(table) ? null : Unreviewed);

    /// <summary>The reason this column is left out, or null. A secret-bearing name is always left out, whatever its type.</summary>
    public static string? ColumnOmitted(string table, string column) =>
        Columns.TryGetValue($"{table}.{column}", out var reason) ? reason : SecretName().IsMatch(column) && !NotSecret.Contains($"{table}.{column}") ? Security : null;

    public static (string Keep, string Reason)? RowFilter(string table) => Rows.TryGetValue(table, out var f) ? f : null;

    /// <summary>Tables written as JSON under <c>configuration/</c> (settings, option lists, roles, packs).</summary>
    public static bool IsConfiguration(string table) =>
        table.StartsWith("cfg.", StringComparison.Ordinal) || table is "iam.roles" or "iam.role_permissions" or "iam.role_data_scopes" or "iam.data_scopes" or "iam.field_policies" or "iam.permissions";

    [GeneratedRegex("(^|_)(password|secret|token|salt|credential|credentials|signature)($|_)|hash|hmac|wrapped_key|install_id")]
    private static partial Regex SecretName();
}
