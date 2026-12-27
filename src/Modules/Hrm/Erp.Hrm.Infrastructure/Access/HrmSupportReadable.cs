using Erp.Kernel.Contracts.Access;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// What a support grant's <c>hrm</c> area may read (slice S1.63b review H2 and M2, R-762): HR set-up and the records support needs to follow a problem, with personal
/// fields read only and salary and restricted fields hidden by the access engine. Requests whose free text or proposed values are personal, pay and tax affairs, the
/// vault and letters, and biometric mappings are excluded with the reason. Every salary-classed table's read is sensitive and never listed.
/// </summary>
public static class HrmSupportReadable
{
    public static SupportReadable List { get; } = new("hrm",
    [
        "hrm.attendance_adjustments.read", "hrm.bulk_update_items.read", "hrm.bulk_updates.read", "hrm.attendance_dashboard.read", "hrm.attendance_days.read", "hrm.attendance_devices.read", "hrm.attendance_events.read",
        "hrm.attendance_exceptions.read", "hrm.attendance_penalties.read", "hrm.attendance_periods.read", "hrm.attendance_reports.read", "hrm.attendance_sites.read", "hrm.benefit_plans.read",
        "hrm.certification_reminders.read", "hrm.checklist_items.read", "hrm.checklist_templates.read", "hrm.checklists.read", "hrm.compliance_obligations.read",
        "hrm.compliance_tasks.read", "hrm.contracts.read", "hrm.course_sessions.read", "hrm.duty_requests.read", "hrm.employment_assignments.read", "hrm.field_duty_assignments.read", "hrm.employments.read",
        "hrm.exchange_rates.read", "hrm.pay_period_rates.read", "hrm.expense_categories.read", "hrm.form_definitions.read", "hrm.form_versions.read", "hrm.goal_updates.read", "hrm.goals.read",
        "hrm.grades.read", "hrm.headcount_budgets.read", "hrm.holidays.read", "hrm.job_postings.read", "hrm.job_versions.read", "hrm.jobs.read", "hrm.restructure_steps.read", "hrm.restructures.read", "hrm.learning_records.read", "hrm.leave_ledger.read",
        "hrm.leave_reports.read", "hrm.leave_request_days.read", "hrm.location_notices.read", "hrm.location_purposes.read", "hrm.leave_requests.read", "hrm.leave_types.read", "hrm.leave_year_end_runs.read", "hrm.loan_types.read",
        "hrm.mandatory_training_rules.read", "hrm.nominations.read", "hrm.optional_holiday_choices.read", "hrm.overtime_entries.read", "hrm.pay_component_versions.read",
        "hrm.pay_components.read", "hrm.pay_periods.read", "hrm.pay_readiness.read", "hrm.pipeline_stages.read", "hrm.pipelines.read", "hrm.person_addresses.read", "hrm.person_contacts.read",
        "hrm.person_duplicate_cases.read", "hrm.person_qualifications.read", "hrm.persons.read", "hrm.policies.read", "hrm.policy_assignments.read",
        "hrm.policy_publications.read", "hrm.policy_versions.read", "hrm.positions.read", "hrm.posting_questions.read", "hrm.probation_records.read",
        "hrm.regularization_requests.read", "hrm.reports.hr.read", "hrm.requisitions.read", "hrm.review_cycles.read", "hrm.review_participants.read",
        "hrm.roster_lines.read", "hrm.rosters.read", "hrm.salary_structures.read", "hrm.separations.read", "hrm.shift_effective.read", "hrm.shift_patterns.read",
        "hrm.scorecard_templates.read", "hrm.shifts.read", "hrm.site_applicability.read", "hrm.statutory_return_templates.read", "hrm.statutory_tables.read", "hrm.strength_exceptions.read", "hrm.team.read",
        "hrm.training_requirements.read", "hrm.unmapped_punches.read", "hrm.leave_restrictions.read",
        "hrm.executive_dashboard.read", // S1.69c: aggregated counts under the small-group floor, no name; the pay tile needs the salary class a support grant never holds
    ],
    new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hrm.headcount_plans.read"] = "headcount plans carry the customer's confidential budgets, growth assumptions and scenarios",
        ["hrm.critical_roles.read"] = "which roles a company treats as critical is confidential succession-planning information",
        ["hrm.succession_candidates.read"] = "it names people as successors with a readiness rating, which is a talent judgement about a person",
        ["hrm.id_cards.read"] = "the card's file carries a person's name and photograph, and its reference is what the card's QR code holds",
        ["hrm.onboarding_buddies.read"] = "it names a new hire's buddy and the reason a buddy was replaced, which is HR's note about two people",
        ["hrm.change_requests.read"] = "a change request keeps the person's current and proposed values as text",
        ["hrm.service_requests.read"] = "free text the employee typed",
        ["hrm.kb.read"] = "the knowledge base is read through its own screens by the employees it is meant for, and its audience rules name people (S1.72c)",
        ["hrm.announcements.read"] = "announcements are read and acknowledged by the employees they reach, and acknowledging is the employee's own act (S1.72c)",
        ["hrm.directory.read"] = "the staff directory lists people by name and role, which a support session never needs (S1.72c)",
        ["hrm.privacy_requests.read"] = "a data subject's own requests",
        ["hrm.tax_declarations.read"] = "tax affairs of a person",
        ["hrm.tax_elections.read"] = "tax affairs with earlier years' income",
        ["hrm.salary_holds.read"] = "pay held from a person, with the reason",
        ["hrm.pay_result_reversals.read"] = "reversals of a person's pay",
        ["hrm.provident_fund_accounts.read"] = "a person's fund account",
        ["hrm.employee_documents.read"] = "the document vault (numbers and kinds of personal documents)",
        ["hrm.employee_letters.read"] = "letters merge pay and personal fields",
        ["hrm.device_user_maps.read"] = "biometric enrolment and its consent",
        ["hrm.interviews.read"] = "interviews name candidates and interviewers (S1.66b)",
        ["hrm.assessments.read"] = "a candidate's assessment results (S1.66b)",
        ["hrm.offers.read"] = "a job offer names a candidate and the terms of the pay offered (S1.66c)",
        ["hrm.talent_pools.read"] = "pools name candidates who agreed to be kept (S1.66c)",
        ["hrm.internal_jobs.read"] = "an employee's own job search: the postings they looked at and the applications they made (S1.66d)",
        ["hrm.reports.mobile.read"] = "the customer's phone fleet, sign-in failures and message delivery (S1.69d): aggregated, but a company's own security picture that support sees through the health screens it is given",
        ["hrm.recruitment_reports.read"] = "hiring counts and the costs a company typed per requisition (S1.66d)",
        ["hrm.location_indicators.read"] = "counts of one person's location exceptions (advice about individuals, S1.64b)",
        ["hrm.tasks.reports.read"] = "task reports name people and their work (S1.67b)",
        ["hrm.location_map.read"] = "where named people punched, by site and day (S1.64c, R-985): people-level location data, never for support",
        ["hrm.location_evidence.read"] = "exact punch positions and the evidence of a punch (S1.64c, R-985): restricted location data, never for support",
        ["hrm.field_journeys.read"] = "where a named employee was through a day, stop by stop (S1.81a, R-1920): people-level location data, never for support",
        ["hrm.loan_change_requests.read"] = "a loan change request carries the employee's own reason in free text (S1.75c)",
        ["hrm.loan_adjustments.read"] = "HR's reason for holding or moving a loan installment is free text about a person (S1.75c)",
        ["hrm.card_statements.read"] = "a corporate card statement lists what named cardholders spent (S1.75d)",
        ["hrm.card_statement_lines.read"] = "a card transaction names the cardholder, the merchant and a reason in free text (S1.75d)",
        ["hrm.timesheets.read"] = "a timesheet says what a named employee worked on, with their own notes (S1.90)",
        ["hrm.timesheet_reports.read"] = "the hours and notes of named employees, by the customer's own clients (S1.90)",
        ["hrm.timesheet_clients.read"] = "the names of the customer's own clients, which support never needs (S1.90)",
        ["hrm.timesheet_projects.read"] = "what the customer works on, for which client and with whom (S1.90)",
        ["hrm.timesheet_project_tasks.read"] = "what the customer works on, for which client (S1.90)",
        ["hrm.travel_requests.read"] = "a travel request says where a named employee goes and why, in free text (S1.75d)",
        ["hrm.travel_request_legs.read"] = "the itinerary of a named employee's trip (S1.75d)",
        ["hrm.travel_advance_entries.read"] = "money advanced to a named employee, with a payment reference (S1.75d)",
        ["hrm.compliance_risk.read"] = "lists named employees with a pay validation flag, an expired contract or a missing registration (S1.75c)",
        ["hrm.tasks.read"] = "task comments, progress notes, reasons and submissions are free text people wrote about their own work (S1.67a)",
    });
}
