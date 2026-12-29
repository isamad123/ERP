using System.Globalization;
using System.Net;
using Erp.CodeGen.Emit;
using Npgsql;
using NpgsqlTypes;

namespace Erp.IntegrationTests.Infrastructure;

/// <summary>
/// Inserts a minimal valid row into any generated table, creating the rows it references first, all inside the
/// caller's transaction. Optional columns are left null; required ones get simple values of the right type; enum
/// columns take their first allowed value. Company-scoped rows all belong to one company, so the composite company
/// foreign keys (README rule 12) hold. Used to prove every table can actually be written and its guards fire.
/// <paramref name="firstValue"/> and <paramref name="companyId"/> let several factories write committed rows into one
/// database without repeating codes (S1.04): each starts its counter where the last stopped and reuses one company.
/// <paramref name="enumChoice"/> picks a later allowed value of enum columns, for a retry after a unique-key clash.
/// </summary>
public sealed class RowFactory(NpgsqlConnection connection, NpgsqlTransaction transaction, ExpectedCatalog catalog, int firstValue = 0, object? companyId = null, int enumChoice = 0)
{
    public static readonly DateOnly Day = new(2026, 1, 15);

    private readonly Dictionary<string, ExpectedTable> _tables = catalog.Tables.ToDictionary(t => t.Database + ":" + t.FullName);
    private object? _companyId = companyId;
    private int _counter = firstValue;

    /// <summary>The company the company-scoped rows of this factory belong to (null until one was needed).</summary>
    public object? CompanyId => _companyId;

    /// <summary>The last value number used; the next factory on the same database starts after it.</summary>
    public int LastValue => _counter;

    /// <summary>Inserts a row; <paramref name="overrides"/> fixes chosen column values (null means SQL null).</summary>
    public async Task<IReadOnlyDictionary<string, object?>> InsertAsync(ExpectedTable table, IReadOnlyDictionary<string, object?>? overrides, CancellationToken ct, int depth = 0)
    {
        if (depth > 25)
        {
            throw new InvalidOperationException($"reference chain too deep at {table.FullName}");
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var fk in table.ForeignKeys)
        {
            // The columns this row chooses; company_id and the target's partition column follow the parent row.
            var own = fk.Columns.Where(c => !(c == "company_id" && table.Traits.Contains("co")) && !IsPartitionColumnOfTarget(fk, c)).ToList();
            var allRequired = own.TrueForAll(c => table.Columns.First(x => x.Name == c).NotNull && c != "id");
            var overridden = overrides is not null && own.Exists(overrides.ContainsKey);
            if (!allRequired || overridden || own.TrueForAll(values.ContainsKey))
            {
                continue; // a null column means PostgreSQL does not check the key (MATCH SIMPLE)
            }

            var parent = await InsertAsync(_tables[table.Database + ":" + fk.Target], ParentValues.GetValueOrDefault(table.FullName + "." + fk.Columns[^1]), ct, depth + 1).ConfigureAwait(false);
            for (var i = 0; i < fk.Columns.Count; i++)
            {
                values[fk.Columns[i]] = parent[fk.TargetColumns[i]];
            }
        }

        foreach (var column in table.Columns)
        {
            if (column.Generated)
            {
                continue;
            }

            if (overrides is not null && overrides.TryGetValue(column.Name, out var fixedValue))
            {
                values[column.Name] = fixedValue;
                continue;
            }

            if (values.ContainsKey(column.Name))
            {
                continue;
            }

            if (column.Name == "company_id" && table.Traits.Contains("co"))
            {
                values[column.Name] = await CompanyAsync(ct).ConfigureAwait(false);
                continue;
            }

            values[column.Name] = !column.NotNull ? (KnownOptional.TryGetValue(table.FullName + "." + column.Name, out var optional) ? optional : null)
                : KnownFormats.TryGetValue(table.FullName + "." + column.Name, out var format) ? format(Interlocked.Increment(ref _formatted))
                : Value(column);
        }

        await InsertRowAsync(table, values, ct).ConfigureAwait(false);
        return values;
    }

    /// <summary>
    /// Columns whose database check asks for a shape the generic value does not have (slice S1.12c: <c>ck_saved_views_list_key</c>
    /// wants a dotted list key; S1.14a: <c>ck_locations_time_zone</c> wants an IANA time zone; S1.20b: a cost allocation summing to 1).
    /// </summary>
    /// <summary>Optional columns a database check needs filled (S1.64a: a circle has its radius, ck_geo_fences_shape_parts; a row names a rule when it names no employment, ck_site_applicability_target).</summary>
    private static readonly Dictionary<string, object> KnownOptional = new(StringComparer.Ordinal)
    {
        ["itg.file_exchanges.source"] = "org.branches", // S1.74d (ck_file_exchanges_content_fields)
        ["itg.file_exchanges.format"] = "csv",
        ["itg.file_exchanges.definition"] = new Json("{}"),
        ["itg.file_exchanges.file_name"] = "branches",
        ["hrm.geo_fences.radius_m"] = 100m,
        ["hrm.travel_advance_entries.reference"] = "PROBE", // S1.75d: a payout names its payment
        ["hrm.site_applicability.rule"] = new Json("{\"conditions\": []}"),
        // S1.67a: a task event's evidence names its task (a plain uuid, no key) and the event (ck_location_evidence_subject).
        ["hrm.location_evidence.task_id"] = Guid.Parse("01930000-0000-7000-8000-000000000067"),
        ["hrm.location_evidence.task_event_kind"] = "start",
        // S1.72a: a case opened by HR names who opened it (ck_cases_source_opener: only an anonymous report has none).
        ["hrm.cases.opened_by"] = Guid.Parse("01930000-0000-7000-8000-000000000072"),
        // S1.82a: an early salary release has exactly one of a share and a cap (ck_early_salary_releases_*).
        ["hrm.early_salary_releases.share_percent"] = 50m,
        // S1.81b: a trail assignment always has a last day (ck_trail_assignments_last_day); a point is stored with its position (tg_trail_points_rules).
        ["hrm.trail_assignments.valid_to"] = new DateOnly(2090, 1, 1),
        ["hrm.trail_points.position"] = new byte[] { 1 },
        ["hrm.task_recurrence_runs.error_key"] = "errors.test", // a day made a task or says why not (ck_task_recurrence_runs_outcome)
    };

    private static readonly Dictionary<string, Func<int, object>> KnownFormats = new(StringComparer.Ordinal)
    {
        ["org.fiscal_calendars.start_month"] = _ => 1,
        ["org.fiscal_calendars.adjustment_periods"] = _ => 0,
        ["org.company_relationships.ownership_percent"] = _ => 50m,
        ["ref.exchange_rates.rate"] = _ => 2m,
        ["cfg.saved_views.list_key"] = n => "org.list_" + n.ToString(CultureInfo.InvariantCulture),
        // S1.14a: a location's time zone must be an IANA name the database knows (rules.yaml org.tg_locations_checks).
        ["org.locations.time_zone"] = _ => "Asia/Karachi",
        // S1.15b: a custom field key is lower-case letters, digits and underscore (ck_custom_field_defs_field_key).
        ["cfg.custom_field_defs.field_key"] = n => "f_" + n.ToString(CultureInfo.InvariantCulture),
        // S1.19c: a text override is in English or Urdu (rules.yaml cfg.tg_text_overrides_rules).
        ["cfg.text_overrides.language"] = _ => "en",
        // S1.20b: an assignment's cost allocation is a list of shares summing to 1 (rules.yaml tg_employment_assignments_cost_allocation_sum).
        ["hrm.employment_assignments.cost_allocation"] = _ => new Json("[{\"cost_center_ref\": \"CC-1\", \"pct\": 1}]"),
        // S1.20d: a payment account without bank details is a cash one (tg_employee_bank_accounts_bank_fields_required), the remainder
        // (tg_employee_bank_accounts_split) with a priority of 1 to 99; a registration's scheme is a lower-case code and, applicable, has
        // no exemption reason (ck_employment_statutory_registrations_scheme_format, _exemption).
        ["hrm.employee_bank_accounts.payment_mode"] = _ => "cash",
        ["hrm.employee_bank_accounts.split_kind"] = _ => "remainder",
        ["hrm.employee_bank_accounts.priority"] = n => (n % 99) + 1,
        ["hrm.employment_statutory_registrations.scheme"] = n => "scheme_" + n.ToString(CultureInfo.InvariantCulture),
        ["hrm.employment_statutory_registrations.is_applicable"] = _ => true,
        // S1.23a: a policy type is a lower-case code; parameters and rules are JSON objects; version numbers start at 1; precedence is
        // 1 to 9999 (ck_policies_policy_type_format, ck_policy_versions_*, ck_policy_assignments_*).
        ["hrm.policies.policy_type"] = n => "type_" + n.ToString(CultureInfo.InvariantCulture),
        ["hrm.policy_versions.parameters"] = _ => new Json("{}"),
        ["hrm.policy_versions.version"] = n => (n % 1000) + 1,
        ["hrm.policy_assignments.rule"] = _ => new Json("{}"),
        ["hrm.policy_assignments.precedence"] = n => (n % 9999) + 1,
        // S1.34a: a pay group's tax-year start month is 1 to 12 and its cut-off and payment offsets 0 to 31 days (tg_pay_groups_rules).
        ["hrm.pay_groups.tax_year_start_month"] = _ => 7,
        ["hrm.pay_groups.cut_off_day"] = _ => 3,
        ["hrm.pay_groups.payment_day"] = _ => 5,
        // S1.28a: a working day names a shift, any other day none (ck_roster_lines_shift); the generated row has no shift, so it is a weekly off.
        ["hrm.roster_lines.day_type"] = _ => "weekly_off",
        // S1.29b: a new penalty is applied, counts from one, and only a leave penalty carries leave units (tg_attendance_penalties_rules).
        ["hrm.attendance_penalties.status"] = _ => "applied",
        ["hrm.attendance_penalties.action"] = _ => "warning",
        ["hrm.attendance_penalties.occurrence"] = n => (n % 30) + 1,
        ["hrm.attendance_penalties.minutes"] = n => n % 600,
        // S1.49b: a self review is by the person themself and every other type by someone else, peer and 360 are anonymous and the others not (tg_review_assignments_rules); the generated parents are different people.
        ["hrm.review_assignments.review_type"] = _ => "manager",
        // S1.31: an adjustment's status history ends with its status (tg_attendance_adjustments_rules).
        ["hrm.attendance_adjustments.status_history"] = _ => new Json("[{\"status\": \"submitted\", \"at\": \"2026-01-15T00:00:00.000000Z\"}]"),
        // S1.36a: a statutory table version is fixed once effective or used by a run (tg_statutory_table_rows_lock); the generated row is a version far in the
        // future that no run uses, so its own generated update and delete stay possible.
        ["hrm.statutory_tables.valid_from"] = _ => new DateOnly(2090, 1, 15),
        // S1.44b: a fund entry has the sign of its kind (a contribution is positive) and a liability accrual starts a period's numbering at 1 with a balance equal to its movement
        // (tg_provident_fund_ledger_balance, tg_liability_accruals_rules); the generated amounts are 1.
        ["hrm.provident_fund_ledger.kind"] = _ => "employee_contribution",
        // S1.82a: an early salary release is made reserved, and its ledger opens with the amount paid (tg_early_salary_releases_rules, tg_early_salary_transactions_rules).
        ["hrm.early_salary_releases.status"] = _ => "reserved",
        ["hrm.early_salary_transactions.kind"] = _ => "paid",
        ["hrm.liability_accruals.seq"] = _ => 1,
        ["hrm.liability_accruals.kind"] = _ => "gratuity",
        // S1.53a: only a retention run has no data subject (ck_privacy_requests_subject); the generated row may leave the person empty.
        ["hrm.privacy_requests.kind"] = _ => "retention",
        // S1.64a: a site's administrators are a list (ck_attendance_sites_owners); a fence is boundary 1 of its site, a circle with a radius (ck_geo_fences_*), and starts far in the
        // future so its generated rows never meet a real one; an applicability row names a rule when it names no employment (ck_site_applicability_target).
        ["hrm.attendance_sites.owner_user_ids"] = _ => new Json("[]"),
        ["hrm.geo_fences.fence_no"] = _ => 1,
        ["hrm.geo_fences.version_no"] = n => n,
        ["hrm.geo_fences.shape"] = _ => "circle",
        ["hrm.geo_fences.source"] = _ => "typed",
        ["hrm.geo_fences.valid_from"] = n => new DateOnly(2090, 1, 1).AddDays(n * 3),
        ["hrm.site_applicability.precedence"] = _ => 10,
        // S1.64c: a purpose names its roles as a list and a retention of 0 to 1200 months (ck_location_purposes_access_roles, _retention).
        ["hrm.location_purposes.access_roles"] = _ => new Json("[]"),
        ["hrm.location_purposes.retention_months"] = _ => 12,
        // S1.64c: an acceptable-use acknowledgement names a text version from 1 and a language code (ck_location_use_acknowledgements_*).
        ["hrm.location_use_acknowledgements.text_version"] = n => n,
        ["hrm.location_use_acknowledgements.language"] = _ => "en",
        // S1.62a: a mapping of a component code names net pay or a component (ck_parallel_run_mappings_target); a difference is written for the comparison number its run has (tg_parallel_run_differences_rules).
        ["hrm.parallel_run_mappings.is_net"] = _ => true,
        // S1.75d: nothing is set against a claim that is not approved (ck_expense_claims_payable); a trip starts as a draft; a ledger entry is a payout of its approved parent's advance.
        ["hrm.expense_claims.company_paid_total"] = _ => 0m,
        ["hrm.expense_claims.advance_applied_total"] = _ => 0m,
        ["hrm.expense_claim_lines.company_paid"] = _ => false,
        ["hrm.card_statement_lines.already_reimbursed"] = _ => false,
        // S1.90: a week starts as the draft of its first version (tg_timesheets_rules, ck_timesheets_version); an entry holds at most a day (ck_timesheet_entries_minutes).
        ["hrm.timesheets.status"] = _ => "draft",
        ["hrm.timesheets.version_no"] = _ => 1,
        ["hrm.timesheet_entries.minutes"] = _ => 60,
        ["hrm.travel_requests.status"] = _ => "draft",
        ["hrm.travel_requests.estimated_cost"] = _ => 1000m,
        ["hrm.travel_request_legs.seq"] = n => n,
        ["hrm.travel_advance_entries.kind"] = _ => "paid",
        ["hrm.travel_advance_entries.amount"] = _ => 1m,
        ["hrm.parallel_run_differences.compare_no"] = _ => 0,
        // S1.61b: an idempotency key has 8 to 100 characters and the first answer a real HTTP status (ck_client_actions_*); an upload names its chunks as an array
        // and never counts more bytes than declared (ck_upload_sessions_*).
        // S1.77a (review H1): a registration window closes after it opened (ck_push_relay_windows_closes); generated timestamps are 2026-01-15 09:00.
        ["cp.push_relay_windows.closes_at"] = _ => new DateTimeOffset(2026, 1, 16, 9, 0, 0, TimeSpan.Zero),
        // S1.74b2: a webhook endpoint names 1 to 50 events and an https address (ck_webhook_endpoints_*).
        ["itg.webhook_endpoints.event_codes"] = _ => new[] { "workflow.task_assigned" },
        ["itg.webhook_endpoints.url"] = n => "https://hooks.example.org/in/" + n.ToString(CultureInfo.InvariantCulture),
        // S1.74b2: a report schedule names 1 to 50 recipients, a time of day as HH:mm and a frequency whose day fields fit (ck_report_schedules_*).
        ["itg.report_schedules.recipients"] = _ => new[] { Guid.NewGuid() },
        ["itg.report_schedules.run_time"] = _ => "08:00",
        ["itg.report_schedules.frequency"] = _ => "daily",
        // S1.74d: an outgoing exchange over a shared folder names its list, format, definition and file name, and no template or server (ck_file_exchanges_*).
        ["itg.file_exchanges.direction"] = _ => "outbound",
        ["itg.file_exchanges.transport"] = _ => "folder",
        ["itg.file_exchanges.content"] = _ => "export",
        ["itg.file_exchanges.auto_commit"] = _ => false,
        ["itg.client_actions.idempotency_key"] = n => "probe-key-" + n.ToString(CultureInfo.InvariantCulture),
        ["itg.client_actions.response_status"] = _ => 201,
        ["itg.upload_sessions.chunk_hashes"] = _ => new Json("[null]"),
        ["itg.upload_sessions.received_bytes"] = _ => 0L,
        ["itg.upload_sessions.declared_size"] = n => 1000L + n,
        ["itg.upload_sessions.chunk_size"] = _ => 262144,
        ["itg.upload_sessions.chunk_count"] = _ => 1,
        // S1.66a: a requisition starts as a draft without a number and asks for at least one person; a posting starts as a draft with a 32-character hexadecimal public id
        // (rules.yaml hrm.tg_requisitions_rules, hrm.tg_job_postings_rules).
        ["hrm.requisitions.status"] = _ => "draft",
        ["hrm.requisitions.requisition_no"] = _ => string.Empty,
        ["hrm.requisitions.headcount"] = _ => 1,
        ["hrm.job_postings.status"] = _ => "draft",
        ["hrm.job_postings.public_id"] = _ => Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()),
        ["hrm.job_postings.language"] = _ => "en",
        // S1.64b: a notice's language is a two or three letter code (ck_location_notices_language); a draft row passes the notice rules.
        ["hrm.location_notices.language"] = _ => "en",
        ["hrm.location_notices.status"] = _ => "draft",
        // S1.64b: the policy mode of an evidence row is one of the capital letters A to D (ck_location_evidence_mode).
        ["hrm.location_evidence.mode"] = _ => "B",
        // S1.81b: a version of the trail rules within the checked ranges and without pauses (ck_trail_policies_*); a notice and an acknowledgement name a language code; a session ends after
        // it opened (ck_trail_sessions_latest_end).
        ["hrm.trail_policies.version_no"] = n => n,
        ["hrm.trail_policies.sample_interval_minutes"] = _ => 5,
        ["hrm.trail_policies.min_movement_m"] = _ => 20,
        ["hrm.trail_policies.accuracy_ceiling_m"] = _ => 100,
        ["hrm.trail_policies.max_points_per_day"] = _ => 60,
        ["hrm.trail_policies.max_minutes_per_day"] = _ => 600,
        ["hrm.trail_policies.grace_minutes"] = _ => 30,
        ["hrm.trail_policies.retention_days"] = _ => 30,
        ["hrm.trail_policies.display_delay_minutes"] = _ => 15,
        ["hrm.trail_policies.pause_allowed"] = _ => false,
        ["hrm.trail_policies.viewers"] = _ => new Json("[]"),
        ["hrm.trail_assignments.include_sub_units"] = _ => false,
        ["hrm.trail_assignments.valid_from"] = _ => new DateOnly(2088, 1, 1), // not begun, so it may still be withdrawn (tg_trail_assignments_rules)
        ["hrm.trail_notices.language"] = _ => "en",
        ["hrm.trail_notices.status"] = _ => "draft",
        ["hrm.trail_acknowledgements.language"] = _ => "en",
        ["hrm.trail_use_acknowledgements.language"] = _ => "en",
        ["hrm.trail_sessions.must_close_at"] = _ => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero),
        // S1.66b: an interview has a round of at least one and ends after it starts (tg_interviews_rules); a rating is for a competency of its card's template and inside its scale
        // (tg_scorecard_scores_rules); a template lists at least one competency.
        ["hrm.interviews.round"] = _ => 1,
        ["hrm.interviews.ends_at"] = _ => new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero),
        ["hrm.resource_assignments.ends_at"] = _ => new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero),
        ["hrm.scorecard_templates.competencies"] = _ => new Json("[{\"code\": \"probe\", \"label\": {\"en\": \"Probe\"}, \"weight\": 1}]"),
        ["hrm.scorecard_templates.scale_min"] = _ => 1,
        ["hrm.scorecard_templates.scale_max"] = _ => 5,
        ["hrm.scorecard_scores.competency_code"] = _ => "probe",
        ["hrm.scorecard_scores.rating"] = _ => 3m,
        // S1.66c: the lines of a draft offer have an amount above zero and a currency of three capital letters (tg_offer_lines_rules).
        ["hrm.offer_lines.amount"] = _ => 1m,
        ["hrm.offer_lines.currency_code"] = _ => "TST",
        // S1.67a: mode and policy version are optional since tasks share the table; the generated row is a task event, which names its task and the event and leaves the
        // mode and policy empty (ck_location_evidence_subject).
        ["hrm.location_evidence.subject_kind"] = _ => "task_event",
        // S1.67a: lists are JSON arrays and policies JSON objects (ck_task_types_json, ck_tasks_json, ck_task_submissions_file_ids, ck_field_duty_assignments_site_ids); a
        // task starts as a draft, so it has no closure reason (ck_tasks_closed_with_reason); an assignee row is active until it is ended (ck_task_assignees_active); a
        // field-duty assignment names at least one site or an area (ck_field_duty_assignments_place).
        ["hrm.task_types.checkpoints"] = _ => new Json("[]"),
        ["hrm.tasks.depends_on"] = _ => new Json("[]"),
        ["hrm.tasks.status"] = _ => "draft",
        // G11: a repeating task (ck_task_recurrences_json, ck_task_recurrences_due).
        ["hrm.task_recurrences.assignees"] = _ => new Json("[]"),
        ["hrm.task_recurrences.weekdays"] = _ => new Json("[]"),
        ["hrm.task_recurrences.due_after_days"] = _ => 2,
        ["hrm.task_assignees.active"] = _ => true,
        ["hrm.task_checkpoints.evidence_kinds"] = _ => new Json("[]"),
        ["hrm.task_submissions.file_ids"] = _ => new Json("[]"),
        ["hrm.field_duty_assignments.site_ids"] = _ => new Json("[\"" + Guid.CreateVersion7() + "\"]"),
        // S1.72a: a case type has at least one stage and lists of outcomes, its other settings are objects (ck_case_types_json); a case starts with no note (ck_cases_notes_head);
        // a note is the first of its new case, following 32 zero bytes, with a list of files (ck_case_notes_file_ids); its hash is worked out in InsertRowAsync (tg_case_notes_chain).
        ["hrm.helpdesk_categories.routing"] = _ => new Json("[]"),
        ["hrm.helpdesk_tickets.kb_suggested"] = _ => new Json("[]"),
        ["hrm.kb_article_versions.audience_rule"] = _ => new Json("{}"),
        ["hrm.case_types.stages"] = _ => new Json("[{\"code\": \"intake\", \"name\": {\"en\": \"Intake\", \"ur\": \"Intake\"}}]"),
        ["hrm.case_types.outcomes"] = _ => new Json("[]"),
        ["hrm.case_types.templates"] = _ => new Json("{}"),
        ["hrm.case_types.routing"] = _ => new Json("{}"),
        ["hrm.case_types.forms"] = _ => new Json("{}"),
        ["hrm.cases.notes_count"] = _ => 0,
        ["hrm.helpdesk_ratings.score"] = _ => 3,
        // S1.72c instalment 2: json columns the generic row cannot guess (object or array shapes the checks demand).
        ["hrm.announcements.audience_rule"] = _ => new Json("{}"),
        ["hrm.polls.options"] = _ => new Json("[{\"code\": \"a\", \"text\": \"A\"}, {\"code\": \"b\", \"text\": \"B\"}]"),
        ["hrm.polls.audience_rule"] = _ => new Json("{}"),
        ["hrm.poll_votes.choices"] = _ => new Json("[\"a\"]"),
        ["hrm.surveys.questions"] = _ => new Json("[{\"code\": \"q1\", \"text\": \"Q\", \"type\": \"rating\"}]"),
        ["hrm.surveys.segment_rule"] = _ => new Json("{}"),
        ["hrm.survey_responses.answers"] = _ => new Json("{}"),
        ["hrm.survey_responses.segment"] = _ => new Json("{}"),
        ["hrm.consumable_entitlements.quantity"] = _ => 1,
        ["hrm.consumable_entitlements.cycle_months"] = _ => 12,
        ["hrm.consumable_issues.quantity"] = _ => 1,
        ["hrm.case_notes.seq"] = _ => 1,
        ["hrm.case_notes.prev_hash"] = _ => new byte[32],
        ["hrm.case_notes.file_ids"] = _ => new Json("[]"),
        // S1.73a instalment 2: the competencies of a job version are a JSON array (ck_job_versions_competencies).
        ["hrm.job_versions.competencies"] = _ => new Json("[]"),
    };

    /// <summary>
    /// Values of the row a reference creates, where the referring row's rule needs a parent of a kind (S1.31: an adjustment is asked for a locked
    /// attendance period, tg_attendance_adjustments_rules; S1.38b: a payment line names a finalized run).
    /// </summary>
    private static readonly Dictionary<string, IReadOnlyDictionary<string, object?>> ParentValues = new(StringComparer.Ordinal)
    {
        ["hrm.attendance_adjustments.period_id"] = new Dictionary<string, object?> { ["status"] = "locked" },
        // S1.66b: a reference check rests on a given reference_check consent (tg_reference_checks_rules).
        ["hrm.reference_checks.consent_id"] = new Dictionary<string, object?> { ["kind"] = "reference_check", ["action"] = "given" },
        // S1.66c: a pool member rests on a given talent_pool consent of its own candidate (tg_talent_pool_members_rules).
        ["hrm.talent_pool_members.consent_id"] = new Dictionary<string, object?> { ["kind"] = "talent_pool", ["action"] = "given" },
        // S1.62a: differences are written only for an imported or compared comparison (tg_parallel_run_differences_rules).
        ["hrm.parallel_run_differences.parallel_run_id"] = new Dictionary<string, object?> { ["status"] = "imported", ["compare_no"] = 0 },
        // S1.75d: money is advanced only for an approved trip and within what was allowed (tg_travel_advance_entries_balance).
        ["hrm.travel_advance_entries.request_id"] = new Dictionary<string, object?> { ["status"] = "approved", ["advance_requested"] = 500m, ["advance_approved"] = 500m },
        // S1.38b: a payment line is made only for a finalized run (tg_payment_lines_final_run).
        ["hrm.payment_lines.source_run_id"] = new Dictionary<string, object?> { ["status"] = "locked" },
        // S1.40b: a payslip is made only for a finalized run (tg_payslips_rules).
        ["hrm.payslips.pay_run_id"] = new Dictionary<string, object?> { ["status"] = "locked" },
        // S1.82a: a release is reserved for an early_salary run that is not yet in review (tg_early_salary_releases_rules).
        ["hrm.early_salary_releases.pay_run_id"] = new Dictionary<string, object?> { ["kind"] = "early_salary", ["status"] = "created" },
        // S1.54d: the shares and workers of a company fund's year are written only while it is approved (tg_company_contribution_lines_frozen), by someone other than
        // who entered the base (tg_company_contributions_rules).
        ["hrm.company_contribution_shares.contribution_id"] = new Dictionary<string, object?> { ["status"] = "approved", ["approved_by"] = Guid.Parse("00000000-0000-7000-8000-0000000054d0") },
        ["hrm.company_contribution_workers.contribution_id"] = new Dictionary<string, object?> { ["status"] = "approved", ["approved_by"] = Guid.Parse("00000000-0000-7000-8000-0000000054d0") },
    };

    private int _formatted;

    private bool IsPartitionColumnOfTarget(ExpectedForeignKey fk, string column) =>
        catalog.Tables.First(t => t.FullName == fk.Target).PartitionColumn == column;

    private async Task<object?> CompanyAsync(CancellationToken ct)
    {
        if (_companyId is null)
        {
            var companies = _tables["tenant:org.companies"];
            var row = await InsertAsync(companies, null, ct).ConfigureAwait(false);
            _companyId = row["id"];
        }

        return _companyId;
    }

    public object Value(ExpectedColumn column)
    {
        var n = ++_counter;
        return column.Kind switch
        {
            "Uuid" => Guid.CreateVersion7(),
            "Code" => "C" + n.ToString(CultureInfo.InvariantCulture),
            "Text" => "t" + n.ToString(CultureInfo.InvariantCulture),
            "Enum" => column.EnumValues[enumChoice % column.EnumValues.Count],
            "FixedText" => Letters(n, int.Parse(column.Type["character(".Length..^1], CultureInfo.InvariantCulture)),
            "I18n" => new Json("{\"en\":\"x\"}"),
            "Json" => new Json("{}"),
            "Date" => Day,
            "Timestamp" => new DateTimeOffset(2026, 1, 15, 9, 0, 0, TimeSpan.Zero),
            "Int4" => n,
            "BigInteger" => (long)n,
            "Bool" => false,
            "Money" or "Qty" or "Rate" or "Pct" or "Numeric" => 1m,
            "Encrypted" or "Hmac" or "Bytea" => new byte[] { 1, (byte)(n % 256) },
            "TextArray" => Array.Empty<string>(),
            "UuidArray" => Array.Empty<Guid>(),
            "Time" => new TimeOnly(9, 0),
            "Inet" => IPAddress.Parse("10.0.0.1"),
            _ => throw new InvalidOperationException(column.Kind),
        };
    }

    private static string Letters(int n, int length)
    {
        var chars = new char[length];
        for (var i = length - 1; i >= 0; i--)
        {
            chars[i] = (char)('A' + (n % 26));
            n /= 26;
        }

        return new string(chars);
    }

    private async Task InsertRowAsync(ExpectedTable table, Dictionary<string, object?> values, CancellationToken ct)
    {
        if (table.FullName == "hrm.trail_points")
        {
            // S1.81b: a point is its session's person's, on its session's day, inside the session (tg_trail_points_rules).
            await using var session = new NpgsqlCommand("select employment_id, session_date, opened_at from hrm.trail_sessions where id = $1", connection, transaction);
            session.Parameters.Add(new NpgsqlParameter { Value = values["session_id"]! });
            await using var reader = await session.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                (values["employment_id"], values["session_date"], values["retention_until"]) = (reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1), reader.GetFieldValue<DateOnly>(1));
                values["captured_at"] = reader.GetFieldValue<DateTimeOffset>(2);
            }
        }

        if (table.FullName == "hrm.timesheet_entries" && values.TryGetValue("timesheet_id", out var sheet))
        {
            // S1.90: an entry is of its week's person (tg_timesheet_entries_rules).
            await using var person = new NpgsqlCommand("select employment_id from hrm.timesheets where id = $1", connection, transaction);
            person.Parameters.Add(new NpgsqlParameter { Value = sheet! });
            values["employment_id"] = await person.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.case_notes")
        {
            // S1.72a: a note continues its case's hash chain (tg_case_notes_chain): its hash covers the previous hash and the note's canonical text.
            var facts = new Erp.Hrm.Application.Relations.CaseNoteFacts((Guid)values["id"]!, (Guid)values["company_id"]!, (Guid)values["case_id"]!, (int)values["seq"]!, (string)values["kind"]!,
                (DateTimeOffset)values["captured_at"]!, values["author_user_id"] as Guid?, values["corrects_note_id"] as Guid?, (byte[])values["body"]!, [], (DateTimeOffset)values["created_at"]!,
                (Guid)values["created_by"]!, (byte[])values["prev_hash"]!, []);
            values["hash"] = Erp.Hrm.Application.Relations.CaseChain.HashOf(facts.PrevHash, facts);
        }

        if (table.FullName == "hrm.policy_acknowledgements" && values.TryGetValue("publication_id", out var publication))
        {
            // S1.24c: an acknowledgement needs a published publication that asks for one (tg_policy_acknowledgements_rules); the generated parent starts as a draft.
            await using var publish = new NpgsqlCommand("update hrm.policy_publications set status = 'published', requires_ack = true, published_at = now() where id = @id and status = 'draft'", connection, transaction);
            publish.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = publication });
            await publish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.applications" && values.TryGetValue("posting_id", out var posting))
        {
            // S1.66a: an application is made only, active, to a published posting of its own company and requisition (tg_applications_rules); the generated posting and its
            // requisition start as drafts, so the requisition is approved (with its number) and the posting published the way the services move them.
            await using var publish = new NpgsqlCommand("""
                update hrm.requisitions r set status = 'pending' from hrm.job_postings p where p.id = @posting and r.id = p.requisition_id and r.status = 'draft';
                update hrm.requisitions r set status = 'approved', requisition_no = 'REQ-T-' || left(replace(r.id::text, '-', ''), 12)
                from hrm.job_postings p where p.id = @posting and r.id = p.requisition_id and r.status = 'pending';
                update hrm.job_postings set status = 'published', published_at = coalesce(published_at, now()) where id = @posting and status = 'draft';
                select requisition_id, company_id from hrm.job_postings where id = @posting;
                """, connection, transaction);
            publish.Parameters.Add(new NpgsqlParameter("posting", NpgsqlDbType.Uuid) { Value = posting });
            await using var reader = await publish.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                values["requisition_id"] = reader.GetGuid(0);
                values["company_id"] = reader.GetGuid(1);
            }

            values["status"] = "active";
        }

        if (table.FullName == "hrm.reference_checks" && values.TryGetValue("consent_id", out var consent) && values.TryGetValue("application_id", out var checkedApplication))
        {
            // S1.66b: the consent must be the one of the candidate of the check's application (tg_reference_checks_rules); the generated application is moved to the consent's candidate
            // the way an approved duplicate merge moves one (the rule that keeps an application's candidate allows exactly that).
            await using var allow = new NpgsqlCommand("select set_config('erp.candidate_merge', 'on', true)", connection, transaction);
            await allow.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await using var align = new NpgsqlCommand("""
                update hrm.applications set candidate_id = (select candidate_id from hrm.candidate_consents where id = @consent) where id = @application;
                select candidate_id from hrm.candidate_consents where id = @consent;
                """, connection, transaction);
            align.Parameters.Add(new NpgsqlParameter("consent", NpgsqlDbType.Uuid) { Value = consent });
            align.Parameters.Add(new NpgsqlParameter("application", NpgsqlDbType.Uuid) { Value = checkedApplication });
            values["candidate_id"] = await align.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.talent_pool_members" && values.TryGetValue("consent_id", out var poolConsent))
        {
            // S1.66c: the member is the candidate of the consent it rests on.
            await using var owner = new NpgsqlCommand("select candidate_id from hrm.candidate_consents where id = @consent", connection, transaction);
            owner.Parameters.Add(new NpgsqlParameter("consent", NpgsqlDbType.Uuid) { Value = poolConsent });
            values["candidate_id"] = await owner.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.retro_adjustments" && values.TryGetValue("original_run_id", out var run) && values.TryGetValue("employment_id", out var employment))
        {
            // S1.39a: an adjustment corrects a final result of the employee in its run, of that run's period (tg_retro_adjustments_once); the generated run is
            // given a result of the employee and locked, and the adjustment names the run's period.
            await using var prepare = new NpgsqlCommand("""
                insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                    worked_days, paid_days, created_at, created_by, updated_at, updated_by, row_version)
                select gen_random_uuid(), r.company_id, r.id, @employment, p.tax_year, p.id, 1, 0, 1, 0, 0, 0, 0, 0, now(), r.created_by, now(), r.created_by, 1
                from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = @run;
                update hrm.pay_runs set status = 'locked' where id = @run;
                select pay_period_id from hrm.pay_runs where id = @run;
                """, connection, transaction);
            prepare.Parameters.Add(new NpgsqlParameter("run", NpgsqlDbType.Uuid) { Value = run });
            prepare.Parameters.Add(new NpgsqlParameter("employment", NpgsqlDbType.Uuid) { Value = employment });
            values["original_pay_period_id"] = await prepare.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.early_salary_releases" && values.TryGetValue("pay_run_id", out var earlyRun))
        {
            // S1.82a: the release is of its run's own period and currency.
            await using var terms = new NpgsqlCommand("select r.pay_period_id, r.currency_code::text, p.start_date, p.end_date from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = @run", connection, transaction);
            terms.Parameters.Add(new NpgsqlParameter("run", NpgsqlDbType.Uuid) { Value = earlyRun });
            await using var reader = await terms.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                values["pay_period_id"] = reader.GetGuid(0);
                values["currency_code"] = reader.GetString(1);
                values["period_start"] = DateOnly.FromDateTime(reader.GetDateTime(2));
                values["period_end"] = DateOnly.FromDateTime(reader.GetDateTime(3));
            }
        }

        if (table.FullName == "hrm.early_salary_transactions" && values.TryGetValue("release_id", out var release))
        {
            // S1.82a: the first entry of a released release is its payment: the generated release is worked out (an amount of 1, a result with that net), its run locked and the
            // release released, in the order the lock does it.
            await using var pay = new NpgsqlCommand("""
                insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                    worked_days, paid_days, created_at, created_by, updated_at, updated_by, row_version)
                select gen_random_uuid(), e.company_id, e.pay_run_id, e.employment_id, p.tax_year, p.id, 1, 0, 1, 0, 0, 0, 0, 0, now(), e.created_by, now(), e.created_by, 1
                from hrm.early_salary_releases e join hrm.pay_periods p on p.id = e.pay_period_id where e.id = @release;
                update hrm.early_salary_releases set paid_amount = 1 where id = @release;
                update hrm.pay_runs set status = 'locked' where id = (select pay_run_id from hrm.early_salary_releases where id = @release);
                update hrm.early_salary_releases set status = 'released' where id = @release;
                select pay_run_id from hrm.early_salary_releases where id = @release;
                """, connection, transaction);
            pay.Parameters.Add(new NpgsqlParameter("release", NpgsqlDbType.Uuid) { Value = release });
            values["pay_run_id"] = await pay.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.pay_period_rates" && values.TryGetValue("pay_period_id", out var ratePeriod))
        {
            // S1.75b: a rate is approved by a second person and converts into the currency of the period's pay group, of the same company (tg_pay_period_rates_rules).
            await using var into = new NpgsqlCommand("select g.currency_code::text from hrm.pay_periods p join hrm.pay_groups g on g.id = p.pay_group_id where p.id = @period", connection, transaction);
            into.Parameters.Add(new NpgsqlParameter("period", NpgsqlDbType.Uuid) { Value = ratePeriod });
            values["to_currency"] = await into.ExecuteScalarAsync(ct).ConfigureAwait(false);
            values["approved_by"] = Guid.Parse("01930000-0000-7000-8000-00000000075b");
            values["reference_rate_id"] = values["source_kind"] is "reference" ? Guid.CreateVersion7() : null;
            values["source_text"] ??= "TEST";
        }

        if (table.FullName == "hrm.pay_result_reversals" && values.TryGetValue("result_id", out var reversed))
        {
            // S1.39b: only a result of a finalized run is reversed (tg_pay_result_reversals_before_payment); the generated result's run is locked first.
            await using var lockRun = new NpgsqlCommand("update hrm.pay_runs set status = 'locked' where id = (select pay_run_id from hrm.pay_results where id = @result)", connection, transaction);
            lockRun.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Uuid) { Value = reversed });
            await lockRun.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (table.FullName == "hrm.attendance_month_totals")
        {
            // S1.52b: the totals are written only by the day trigger or the rebuild (tg_attendance_month_totals_guard); the row of this test is written as the rebuild would.
            await using var rebuild = new NpgsqlCommand("select set_config('hrm.month_totals_rebuild', 'on', true)", connection, transaction);
            await rebuild.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var columns = values.Keys.ToList();
        var sql = $"insert into {table.FullName} ({string.Join(", ", columns)}) values ({string.Join(", ", columns.Select((_, i) => "@p" + i.ToString(CultureInfo.InvariantCulture)))})";
#pragma warning disable CA2100 // Table and column names come from the generated catalogue; values are parameters.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        for (var i = 0; i < columns.Count; i++)
        {
            command.Parameters.Add(Parameter("p" + i.ToString(CultureInfo.InvariantCulture), values[columns[i]], table.Columns.First(c => c.Name == columns[i])));
        }

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static NpgsqlParameter Parameter(string name, object? value, ExpectedColumn column)
    {
        var type = column.Kind switch
        {
            "Uuid" => NpgsqlDbType.Uuid,
            "I18n" or "Json" => NpgsqlDbType.Jsonb,
            "Date" => NpgsqlDbType.Date,
            "Timestamp" => NpgsqlDbType.TimestampTz,
            "Int4" => NpgsqlDbType.Integer,
            "BigInteger" => NpgsqlDbType.Bigint,
            "Bool" => NpgsqlDbType.Boolean,
            "Money" or "Qty" or "Rate" or "Pct" or "Numeric" => NpgsqlDbType.Numeric,
            "Encrypted" or "Hmac" or "Bytea" => NpgsqlDbType.Bytea,
            "TextArray" => NpgsqlDbType.Array | NpgsqlDbType.Text,
            "UuidArray" => NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            "Time" => NpgsqlDbType.Time,
            "Inet" => NpgsqlDbType.Inet,
            "FixedText" => NpgsqlDbType.Char,
            _ => NpgsqlDbType.Text,
        };
        return new NpgsqlParameter(name, type) { Value = value is Json j ? j.Text : value ?? DBNull.Value };
    }

    /// <summary>A jsonb literal.</summary>
    public sealed record Json(string Text);
}
