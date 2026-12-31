using Erp.Kernel.Infrastructure.Access;

namespace Erp.UnitTests.Access;

/// <summary>
/// S1.81c (R-1927; FR-KRN-IAM-10, FR-ADM-ROL-03, FR-HRM-ROL-03): a pattern in a baseline role also matches every permission added after it. The four roles of R-534 (and the
/// executive) must never receive one by accident, so everything a pattern gives them is on a reviewed list, and what a ruling reserves to named roles is held by nobody else.
/// </summary>
public sealed class BaselineWildcardTests
{
    private static readonly string[] MaskedRoles = ["line_manager", "payroll_approver", "finance_approver", "auditor", "executive"];

    /// <summary>Permissions a ruling reserves, with the only baseline roles that may hold them.</summary>
    private static readonly (string Pattern, string[] Holders, string Ruling)[] Reserved =
    [
        ("hrm.location_evidence.read", ["hr_admin"], "R-973: positions, never the four masked roles"),
        ("hrm.location_map.read", ["hr_admin", "line_manager"], "R-973"),
        ("hrm.location_map.executive", ["map_viewer"], "R-983, R-3476: the role for the two maps and no other"),
        ("hrm.field_journeys.read", ["hr_admin", "line_manager"], "R-1920: a person's stops, never the other masked roles"),
        ("hrm.field_journeys.manage", ["hr_admin"], "R-1920"),
        ("hrm.location_indicators.read", ["hr_admin"], "R-885"),
        ("hrm.trails.read_person", ["hr_admin"], "R-1941: one person's trail with positions"),
        ("hrm.trails.read_team", ["line_manager"], "R-1941: direct reports only"),
        ("hrm.trails.assign", ["hr_admin"], "R-1930"),
        ("hrm.trails.configure", ["hr_admin"], "R-1934"),
        ("hrm.attendance_sites.*", ["hr_admin"], "R-797"),
        ("hrm.geo_fences.*", ["hr_admin"], "R-797"),
        ("hrm.site_applicability.*", ["hr_admin"], "R-797"),
        ("hrm.tasks.view_location", ["hr_admin"], "R-1053"),
        ("hrm.tasks.map_executive", ["map_viewer"], "R-1053, R-3476: the role for the two maps and no other"),
        ("hrm.candidates.*", ["hr_admin", "recruiter"], "S1.66a: the masked roles get no candidate permission"),
        ("hrm.applications.*", ["hr_admin", "recruiter"], "S1.66a"),
        ("hrm.interviews.*", ["hr_admin", "recruiter"], "S1.66b"),
        ("hrm.assessments.*", ["hr_admin", "recruiter"], "S1.66b"),
        ("hrm.offers.*", ["hr_admin", "recruiter"], "R-1180"),
        ("hrm.talent_pools.*", ["hr_admin", "recruiter"], "R-1180"),
        ("hrm.headcount_plans.*", ["hr_admin"], "S1.73: no masked role"),
        ("hrm.headcount_plan_lines.*", ["hr_admin"], "S1.73"),
        ("hrm.critical_roles.*", ["hr_admin"], "S1.73"),
        ("hrm.succession_candidates.*", ["hr_admin"], "S1.73"),
        ("hrm.cases.audit", ["case_auditor"], "R-3258: the auditor of cases alone, given to a named person"),
        ("hrm.cases.create", ["case_officer"], "R-3258: never HR Admin or another shipped role"),
        ("hrm.case_types.manage", ["case_officer"], "R-3258"),
        ("hrm.cases.member_access", [], "R-1192: never a role grant"),
        ("hrm.application_answers.read", ["hr_admin", "recruiter"], "R-3266: what a candidate answered"),
        ("hrm.pay_inputs.create", ["payroll_officer", "payroll_manager"], "R-3415: who enters pay"),
        ("hrm.pay_inputs.cancel", ["payroll_officer", "payroll_manager"], "R-3415"),
        ("hrm.compensation_assignments.create", ["payroll_officer", "payroll_manager"], "R-3415"),
        ("hrm.compensation_lines.create", ["payroll_officer", "payroll_manager"], "R-3415"),
        ("hrm.pay.change.approve", ["payroll_manager"], "R-3415: who approves pay, never who only enters it"),
        ("hrm.pay.salary_history.read_own", ["employee"], "R-3265: one's own salary only"),
    ];

    /// <summary>
    /// What the auditor reads through its patterns, compared for S1.81c with the rulings on baseline roles: the read-only access to data of spec 06a section 28.1 and spec 02
    /// section 23, salary read only, personal fields masked and restricted fields hidden by the role's field rules (R-610). Known and still open: values the field rules do not
    /// reach (unclassed copies R-614, files opened without field rules R-2002). Before adding a code here, check that the endpoint applies those field rules, or
    /// shows nothing personal, and that no ruling reserves it; otherwise add it to the <c>except</c> list of the auditor in the HR <c>baseline-roles.json</c>.
    /// </summary>
    private static readonly HashSet<string> Reviewed = [.. """
        aud.access_log.view aud.changes.view aud.export aud.history.view aud.security_events.view aud.verify cfg.custom_field_defs.read cfg.custom_objects.read
        cfg.custom_records.read cfg.feature_flag_overrides.read cfg.field_classifications.read cfg.form_drafts.read cfg.home_layouts.read cfg.installed_packs.read cfg.labels.read
        cfg.licence.read cfg.numbering_schemes.read cfg.numbering_voids.read cfg.option_list_items.read cfg.option_lists.read cfg.pack_items.read
        cfg.setting_value_history.read cfg.setting_values.read cfg.setup_tasks.read cfg.status_model_rules.read cfg.status_models.read cfg.text_overrides.read
        cfg.translations.read doc.generated_documents.read doc.print_jobs.read doc.printers.read doc.retention_rules.read doc.template_versions.read doc.templates.read
        hrm.announcements.read hrm.attendance_adjustments.read hrm.attendance_dashboard.read hrm.attendance_days.read hrm.attendance_devices.read
        hrm.attendance_events.read hrm.attendance_exceptions.read hrm.attendance_penalties.read hrm.attendance_periods.read hrm.attendance_reports.read
        hrm.benefit_claims.read hrm.benefit_enrollments.read hrm.benefit_plans.read hrm.bulk_update_items.read hrm.bulk_updates.read hrm.certification_reminders.read
        hrm.change_requests.read hrm.checklist_items.read hrm.checklist_templates.read hrm.checklists.read hrm.comp.allowances.read hrm.comp.bands.read
        hrm.comp.rewards.read hrm.company_contribution_shares.read hrm.company_contribution_workers.read hrm.company_contributions.read hrm.compensation_assignments.read
        hrm.compensation_lines.read hrm.compliance_obligations.read hrm.compliance_risk.read hrm.compliance_tasks.read hrm.contracts.read hrm.course_sessions.read
        hrm.courses.read hrm.device_user_maps.read hrm.directory.read hrm.duty_requests.read hrm.employee_bank_accounts.read hrm.employee_documents.read
        hrm.employee_letters.read hrm.employment_assignments.read hrm.employment_events.read hrm.employment_statutory_registrations.read hrm.employments.read
        hrm.card_statement_lines.read hrm.card_statements.read hrm.travel_advance_entries.read hrm.travel_requests.read
        hrm.exchange_rates.read hrm.executive_dashboard.read hrm.expense_categories.read hrm.expense_claim_lines.read hrm.expense_claims.read
        hrm.field_duty_assignments.read hrm.final_settlement_items.read hrm.final_settlement_lines.read hrm.final_settlements.read hrm.form_definitions.read
        hrm.form_versions.read hrm.goal_updates.read hrm.goals.read hrm.grades.read hrm.headcount_budgets.read hrm.holidays.read hrm.id_cards.read
        hrm.increment_cycles.read hrm.increment_proposals.read hrm.internal_jobs.read hrm.job_postings.read hrm.job_versions.read hrm.jobs.read hrm.kb.read
        hrm.learning_records.read hrm.leave_ledger.read hrm.leave_reports.read hrm.leave_request_days.read hrm.leave_requests.read hrm.leave_restrictions.read
        hrm.leave_types.read hrm.leave_year_end_runs.read hrm.liability_accruals.read hrm.loan_adjustments.read hrm.loan_change_requests.read hrm.loan_installments.read
        hrm.loan_reports.read hrm.loan_transactions.read hrm.loan_types.read hrm.loans.read hrm.location_notices.read hrm.location_purposes.read
        hrm.mandatory_training_rules.read hrm.nominations.read hrm.onboarding_buddies.read hrm.optional_holiday_choices.read hrm.overtime_entries.read
        hrm.parallel_run_differences.read hrm.parallel_run_lines.read hrm.parallel_run_mappings.read hrm.parallel_runs.read hrm.pay.compensation.read
        hrm.pay.gratuity.read hrm.pay.journal.read hrm.pay.results.read hrm.pay.trace.read hrm.pay_component_versions.read hrm.pay_components.read hrm.pay_groups.read
        hrm.pay_inputs.read hrm.pay_period_rates.read hrm.pay_periods.read hrm.pay_readiness.read hrm.pay_reports.read hrm.pay_result_lines.read hrm.pay_result_reversals.read hrm.pay_results.read
        hrm.pay_run_employees.read hrm.pay_runs.read hrm.payment_batches.read hrm.payment_lines.read hrm.person_addresses.read hrm.person_contacts.read
        hrm.person_duplicate_cases.read hrm.person_identifiers.read hrm.person_qualifications.read hrm.person_relations.read hrm.persons.read hrm.pipeline_stages.read
        hrm.pipelines.read hrm.policies.read hrm.policy_assignments.read hrm.policy_publications.read hrm.policy_versions.read hrm.positions.read
        hrm.posting_questions.read hrm.previous_employer_income.read hrm.privacy_requests.read hrm.probation_records.read hrm.provident_fund_accounts.read
        hrm.provident_fund_ledger.read hrm.recruitment_reports.read hrm.regularization_requests.read hrm.reports.hr.read hrm.reports.mobile.read hrm.requisitions.read
        hrm.restructure_steps.read hrm.restructures.read hrm.retro_adjustments.read hrm.review_cycles.read hrm.review_participants.read hrm.roster_lines.read
        hrm.rosters.read hrm.salary_bands.read hrm.salary_holds.read hrm.salary_structure_components.read hrm.salary_structures.read hrm.scorecard_templates.read
        hrm.separations.read hrm.service_requests.read hrm.session_enrollments.read hrm.shift_effective.read hrm.shift_patterns.read hrm.shifts.read
        hrm.statutory_return_templates.read hrm.statutory_returns.read hrm.statutory_table_rows.read hrm.statutory_tables.read hrm.strength_exceptions.read
        hrm.timesheet_clients.read hrm.timesheet_project_tasks.read hrm.timesheet_projects.read hrm.timesheet_reports.read hrm.timesheets.read
        hrm.tasks.read hrm.tasks.reports.read hrm.tax_declaration_lines.read hrm.tax_declarations.read hrm.tax_election_years.read hrm.tax_elections.read
        hrm.taxpayer_class_records.read hrm.team.read hrm.training_bonds.read hrm.training_requirements.read hrm.unmapped_punches.read iam.api_clients.read
        iam.data_scopes.read iam.delegations.read iam.devices.read iam.field_policies.read iam.keys.read iam.maker_checker_requests.read iam.permissions.read
        iam.roles.read iam.security_alerts.read iam.security_dashboard.read iam.sod.read iam.support_grants.read iam.user_group_roles.read iam.user_groups.read
        iam.user_roles.read iam.users.read itg.account_mappings.read itg.accounting_events.read itg.connectors.read itg.export_jobs.read itg.import_batch_errors.read
        itg.import_batch_rows.read itg.import_batches.read itg.import_templates.read itg.journal_exports.read itg.report_schedule_runs.read itg.report_schedules.read
        itg.webhook_attempts.read itg.webhook_deliveries.read itg.webhook_endpoints.read job.definitions.read job.run_logs.read job.runs.read ntf.catalogue.read
        ntf.in_app_items.read ntf.outbound_messages.read ntf.preferences.read ntf.subscriptions.read ntf.templates.read org.branches.read org.companies.read
        org.company_bank_accounts.read org.company_registrations.read org.company_relationships.read org.fiscal_calendars.read org.fiscal_periods.read org.locations.read
        org.org_hierarchies.read org.org_unit_links.read org.org_unit_types.read org.org_units.read ref.banks.read ref.calendars.read ref.currencies.read
        ref.exchange_rate_types.read ref.exchange_rates.read ref.holidays.read wf.workflow_definitions.read wf.workflow_history.read wf.workflow_instances.read
        wf.workflow_tasks.read wf.workflow_versions.read
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)];

    private static readonly Lazy<List<AccessManifest>> Manifests = new(() =>
        [.. new[] { "src/Platform/Erp.Kernel.Infrastructure/Access", "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access" }.Select(f => AccessManifest.Load(Path.Combine(Root(), f)))]);

    private static readonly Lazy<List<string>> Codes = new(() =>
        [.. AccessSetup.HandWritten.Concat(Manifests.Value.SelectMany(m => m.Permissions)).Select(p => p.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);

    private static List<BaselineRole> Entries(string role) => [.. Manifests.Value.SelectMany(m => m.Roles).Where(r => r.Code == role)];

    /// <summary>The role's permissions as the set-up grants them: every entry of every module, less what any entry excludes.</summary>
    private static HashSet<string> Held(string role, bool patternsOnly = false)
    {
        var entries = Entries(role);
        var given = entries.SelectMany(r => r.Permissions).Where(p => !patternsOnly || p.Contains('*', StringComparison.Ordinal)).SelectMany(p => AccessSetup.Matching(p, Codes.Value));
        return [.. given.Except(entries.SelectMany(r => r.Except ?? []).SelectMany(p => AccessSetup.Matching(p, Codes.Value)), StringComparer.Ordinal)];
    }

    [Trait("Requirement", "FR-KRN-IAM-10")]
    [Fact]
    public void FR_KRN_IAM_10_S181c_everything_a_pattern_gives_a_masked_role_was_reviewed()
    {
        foreach (var role in MaskedRoles)
        {
            var added = Held(role, patternsOnly: true).Except(Reviewed, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            Assert.True(added.Count == 0, $"{role} receives through a pattern, not reviewed (see the comment on the list):\n{string.Join('\n', added)}");
        }

        var gone = Reviewed.Except(Held("auditor", patternsOnly: true), StringComparer.Ordinal).ToList();
        Assert.True(gone.Count == 0, "on the reviewed list but no longer given: " + string.Join(", ", gone));
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-ADM-ROL-03")]
    [Fact]
    public void FR_HRM_ROL_03_ADM_ROL_03_S181c_a_reserved_permission_is_held_by_no_other_baseline_role()
    {
        foreach (var (pattern, holders, ruling) in Reserved)
        {
            var codes = AccessSetup.Matching(pattern, Codes.Value).ToHashSet(StringComparer.Ordinal);
            Assert.True(codes.Count > 0, $"{pattern} names no permission");
            foreach (var role in Manifests.Value.SelectMany(m => m.Roles).Select(r => r.Code).Distinct(StringComparer.Ordinal).Except(holders, StringComparer.Ordinal))
            {
                var held = Held(role).Intersect(codes, StringComparer.Ordinal).ToList();
                Assert.True(held.Count == 0, $"{role} holds {string.Join(", ", held)}, reserved by {ruling}");
            }
        }
    }

    /// <summary>A permission a shipped role once named and no longer has (R-3147, R-3269): the exclusion stays, so that <c>migrate</c> takes it from customers made before.</summary>
    private static readonly HashSet<(string Role, string Permission)> TakenBack = [("hr_admin", "hrm.loans.installments_adjust"), ("hr_admin", "hrm.attendance.kiosk"), ("hr_admin", "hrm.attendance.qr_display")];

    [Trait("Requirement", "FR-HRM-LON-04")]
    [Fact]
    public void R3147_R3269_a_right_a_shipped_role_gave_back_belongs_to_the_one_role_it_is_the_work_of()
    {
        var roles = Manifests.Value.SelectMany(m => m.Roles).Select(r => r.Code).Distinct(StringComparer.Ordinal);
        Assert.Equal(["payroll_manager"], roles.Where(r => Held(r).Contains("hrm.loans.installments_adjust")));
        Assert.All(["hrm.attendance.kiosk", "hrm.attendance.qr_display"], p => Assert.Equal(["attendance_screen"], roles.Where(r => Held(r).Contains(p))));
        Assert.All(TakenBack, t => Assert.Contains(Entries(t.Role), r => r.Except?.Contains(t.Permission) == true && !r.Permissions.Contains(t.Permission)));
    }

    [Fact]
    public void S181c_every_exclusion_names_a_registered_permission_that_the_role_would_otherwise_receive()
    {
        foreach (var role in Manifests.Value.SelectMany(m => m.Roles).Select(r => r.Code).Distinct(StringComparer.Ordinal))
        {
            var entries = Entries(role);
            var given = entries.SelectMany(r => r.Permissions).SelectMany(p => AccessSetup.Matching(p, Codes.Value)).ToHashSet(StringComparer.Ordinal);
            Assert.All(entries.SelectMany(r => r.Except ?? []).Where(e => !TakenBack.Contains((role, e))), e => Assert.True(AccessSetup.Matching(e, given).Any(), $"{role} excludes {e}, which none of its entries gives"));
        }

        // What migrate names whoever holds it (R-1928): a registered permission with a shipped holder that names it.
        var reserved = Manifests.Value.SelectMany(m => m.Reserved).ToList();
        Assert.Contains("hrm.location_evidence.read", reserved);
        Assert.All(reserved, p => Assert.Equal([p is "hrm.location_map.executive" or "hrm.tasks.map_executive" ? "map_viewer" : "hr_admin"], Manifests.Value.SelectMany(m => m.Roles).Where(r => r.Permissions.Contains(p)).Select(r => r.Code).Distinct()));
        Assert.All(reserved, p => Assert.Contains(p, Codes.Value));
        Assert.Equal(19, Entries("auditor").Sum(r => r.Except?.Count ?? 0)); // S1.75d (R-2060): the itinerary of a trip; G1 (R-3266): the answers of candidates
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Erp.sln not found");
    }
}
