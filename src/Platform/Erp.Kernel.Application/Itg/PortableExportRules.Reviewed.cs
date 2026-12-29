namespace Erp.Kernel.Application.Itg;

/// <summary>
/// The tables somebody decided may go into a portable export (review R4). A new table is left out until it is added here, after asking: is it confidential
/// or anonymous, does a service hide some of its rows from readers of the table (then it needs a row rule), and does it hold a secret or a position?
/// </summary>
public static partial class PortableExportRules
{
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["cfg"] =
        """
        config_versions custom_field_defs custom_objects custom_records feature_flag_overrides feature_flags field_classifications home_layouts installed_packs labels numbering_counters
        numbering_schemes numbering_voids option_list_items option_lists pack_items saved_views setting_value_history setting_values settings
        setup_tasks status_model_rules text_overrides
        """,
        ["doc"] =
        """
        files generated_documents printers retention_rules template_versions templates
        """,
        ["hrm"] =
        """
        announcement_audience announcements application_answers application_files application_stage_history applications assessments asset_issues
        asset_returns asset_types assets attendance_adjustments attendance_days attendance_devices attendance_events attendance_exceptions
        attendance_month_totals attendance_penalties attendance_periods attendance_sites benefit_claims benefit_enrollments benefit_plans
        bulk_update_items bulk_updates calibration_adjustments candidate_accounts candidate_consents candidates case_types certification_reminders
        card_statement_lines card_statements change_requests check_ins checklist_items checklist_template_items checklist_templates checklists company_contribution_shares
        company_contribution_workers company_contributions compensation_assignments compensation_lines compliance_obligations compliance_tasks
        consumable_entitlements consumable_issues contracts course_sessions courses critical_roles device_user_maps duty_requests
        early_salary_releases early_salary_transactions employee_bank_accounts employee_documents employee_letters employment_assignments employment_events employment_statutory_registrations
        employments exchange_rates expense_categories expense_claim_lines expense_claims expiry_reminders feedback_entries field_duty_assignments
        field_journey_day_people field_journey_days field_journey_members field_journeys
        final_settlement_items final_settlement_lines final_settlements form_definitions form_responses form_versions geo_fences goal_updates
        goals grades headcount_budgets headcount_plan_lines headcount_plans helpdesk_canned helpdesk_categories helpdesk_messages
        helpdesk_queue_members helpdesk_queues helpdesk_ratings helpdesk_ticket_links helpdesk_tickets id_cards improvement_plan_items
        improvement_plans increment_cycles increment_proposals interview_panel interviews job_postings job_versions jobs kb_article_versions
        kb_articles kb_votes learning_records leave_ledger leave_request_days leave_requests leave_restrictions leave_types leave_year_end_runs
        liability_accruals loan_adjustments loan_change_requests loan_installments loan_transactions loan_types loans location_acknowledgements
        location_evidence location_notices location_purposes location_use_acknowledgements mandatory_training_rules nominations offer_lines offers
        onboarding_buddies optional_holiday_choices overtime_entries parallel_run_differences parallel_run_lines parallel_run_mappings
        parallel_runs pay_component_versions pay_components pay_groups pay_inputs pay_period_rates pay_periods pay_result_lines pay_result_reversals pay_results
        pay_run_employees pay_runs pay_traces payment_batches payment_lines payslip_deliveries payslips person_addresses person_contacts
        person_duplicate_cases person_identifiers person_qualifications person_relations persons pipeline_stages pipelines policies
        policy_acknowledgements policy_assignments policy_audience policy_publications policy_versions poll_receipts polls positions
        posting_questions previous_employer_income privacy_requests probation_records provident_fund_accounts provident_fund_ledger
        reference_checks regularization_requests requisition_costs requisition_hires requisitions resource_assignments resources restructure_steps
        restructures retro_adjustments review_cycles review_participants roster_lines rosters salary_bands salary_holds
        salary_structure_components salary_structures scorecard_scores scorecard_templates scorecards separations service_requests
        session_enrollments shifts site_applicability statutory_return_templates statutory_returns statutory_table_rows statutory_tables
        strength_exceptions succession_candidates survey_invites surveys talent_placements talent_pool_members talent_pools task_activity
        task_assignees task_checkpoints task_recurrence_runs task_recurrences task_reminders task_submissions task_templates task_types tasks tax_declaration_lines tax_declarations
        tax_election_years tax_elections taxpayer_class_records trail_acknowledgements trail_assignment_members trail_assignments trail_notices
        timesheet_clients timesheet_entries timesheet_project_members timesheet_project_tasks timesheet_projects timesheets
        trail_policies trail_protected_members trail_use_acknowledgements training_bonds training_requirements travel_advance_entries
        travel_request_legs travel_requests unmapped_punches
        """,
        ["iam"] =
        """
        api_client_usage api_client_windows api_clients data_scopes delegations field_policies permissions role_data_scopes role_permissions roles
        security_alert_rules sod_findings sod_rules support_grant_mirrors user_group_members user_group_roles user_groups user_roles users
        """,
        ["itg"] =
        """
        account_mappings accounting_event_exports accounting_events connectors export_jobs file_exchanges import_batch_errors import_batch_rows import_batches
        import_templates journal_exports report_schedule_runs report_schedules webhook_attempts webhook_deliveries webhook_endpoints
        """,
        ["ntf"] =
        """
        preferences subscriptions templates
        """,
        ["org"] =
        """
        branches companies company_bank_accounts company_registrations company_relationships fiscal_calendars fiscal_periods locations
        org_hierarchies org_unit_links org_unit_types org_units
        """,
        ["ref"] =
        """
        banks calendars countries currencies exchange_rate_types exchange_rates holidays
        """,
        ["wf"] =
        """
        workflow_definitions workflow_history workflow_instances workflow_tasks workflow_versions
        """,
    };

    private static readonly HashSet<string> ReviewedTables = Reviewed
        .SelectMany(s => s.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(t => $"{s.Key}.{t}"))
        .ToHashSet(StringComparer.Ordinal);

    public static bool IsReviewed(string table) => ReviewedTables.Contains(table);
}
