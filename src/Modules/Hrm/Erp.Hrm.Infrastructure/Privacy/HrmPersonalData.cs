using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The HR module's part of a person's data (contract <see cref="IPersonalDataSource"/>, slice S1.53a ruling Q1; GHR-05, FR-HRM-PRV-04, PRV-10). Every HR table that the
/// data design locates by person or employment belongs to exactly one category below (a test keeps this in step with the data design).
/// <list type="bullet">
/// <item>The export reads each table generically through the generated audit catalogue (its person or employment column), as JSON. A lookup code (blind index) is never
/// exported; an encrypted value is decrypted only when it is the subject's own personal value; a secret, a restricted value (cases, rehire notes, an anonymous rater)
/// and the classed values of relatives are withheld with the reason.</item>
/// <item>Erasure (ruling Q2): records nobody depends on are deleted (contacts, addresses, qualifications, vault papers); records others point at are anonymised by an
/// irreversible replacement that keeps statistics (the person: names replaced, birth date to the first of January of its year, gender and nationality kept; identifiers,
/// bank accounts and registrations re-encrypted as "erased" with a random lookup code; relatives; the snapshots of change and service requests). Employment, time, payroll
/// and talent records are kept: they are statutory or signed records (FR-XM-05), and become anonymous once the identity is.</item>
/// </list>
/// Changes go through the HR context, so the change log records each one (classed values under the person's key, which the kernel destroys last).
/// </summary>
internal sealed partial class HrmPersonalData(
    HrmDbContext db,
    IClock clock,
    IFieldEncryptorProvider keys,
    IPersonalFiles files,
    IEnumerable<IAttachmentOwner> owners,
    Letters.LetterTypes letterTypes,
    IRequestErasure copies) : IPersonalDataSource
{
    public const string Contact = "contact";
    public const string Family = "family";
    public const string Qualifications = "qualifications";
    public const string Documents = "documents";
    public const string Requests = "requests";
    public const string EmploymentRecords = "employment";
    public const string Time = "time";
    public const string Tasks = "tasks";

    /// <summary>Employee-relations cases (slice S1.72a, R-1200): kept, never erased or anonymised away by the generic tools; part b adds their retention and export.</summary>
    public const string Cases = "cases";

    /// <summary>HR helpdesk tickets and the knowledge base's votes (slice S1.72c, R-1451): kept for the period set for the helpdesk, the identity waits for it.</summary>
    public const string Helpdesk = "helpdesk";

    /// <summary>Announcement acknowledgements, poll receipts and votes and survey invitations (slice S1.72c instalment 2, R-1551): kept for the period set for engagement, the identity waits for it.</summary>
    public const string Engagement = "engagement";
    /// <summary>Who held which asset, who booked which resource and who received which consumable (slice S1.72d, R-1565): kept for the period set for assets.</summary>
    public const string Assets = "assets";

    /// <summary>The refusal while a person is a party to an open case or one on legal hold (S1.72b).</summary>
    public const string CaseOpen = "privacy.refused.case_open";
    public const string Payroll = "payroll";

    /// <summary>Claims under benefit plans (G8): their receipts and the reason of a decision are health data and go once the payroll records' period is over; the amounts stay, as every payment does.</summary>
    public const string BenefitClaims = "benefit_claims";
    public const string Talent = "talent";
    public const string Recruitment = "recruitment";

    /// <summary>The kept positions of phone punches (slice S1.64c, R-972, R-980): cleared by the purge job after their retention day, or by an approved erasure.</summary>
    public const string Location = "location";

    /// <summary>The kept positions of work-time trails (slice S1.81b, R-1944): cleared by the purge job after their last day, or by an approved erasure; the sessions' times stay with the time records.</summary>
    public const string Trails = "trails";

    public const string ErasedName = "Erased";
    public const string UnreadableValue = "privacy.withheld.unreadable";

    private const int RowLimit = 20000;

    /// <summary>Encrypted columns that hold a secret, never exported even to the subject.</summary>
    private static readonly HashSet<string> SecretColumns = new(StringComparer.Ordinal) { "hrm.payslip_passwords.secret" };

    /// <summary>Columns kept in a stored form of their own, put in a copy as the application reads them (S1.52b, CR-130 c: a day's explanation is stored compact).</summary>
    private static readonly Dictionary<string, string> ReadForms = new(StringComparer.Ordinal)
    {
        ["hrm.attendance_days"] = " || jsonb_build_object('explanation', hrm.attendance_explanation(t.explanation))",
    };

    /// <summary>
    /// Tables whose rows about the person are also answers by others (review S1.53a finding 2): only the person's own answers are exported; what others answered is shown by the
    /// review results under their anonymity, minimum-respondent and sign-off rules (S1.48a, S1.49b), never in the copy. The filter is a constant; its parameter is the
    /// person's employments ($2).
    /// </summary>
    private static readonly Dictionary<string, string> OwnAnswersOnly = new(StringComparer.Ordinal)
    {
        ["hrm.form_responses"] = " and t.respondent_employment_id = any($2)",
        ["hrm.review_assignments"] = " and t.reviewer_employment_id = any($2)",
    };

    /// <summary>Columns that name other people or carry their words (review S1.53a findings 2 and 8): who wrote a row, a duplicate's other person and the decision note.</summary>
    private static readonly HashSet<string> OtherPersonColumns = new(StringComparer.Ordinal)
    {
        "created_by", "updated_by", "deleted_by", "hrm.person_duplicate_cases.other_person_id", "hrm.person_duplicate_cases.decision_note", "hrm.review_assignments.decline_reason",
    };

    /// <summary>
    /// Restricted columns that are the person's own and go into their copy decrypted (review S1.64b L3, R-980): the position of their own phone punches (ATT-79 shows it to them
    /// already), and what they wrote with a resignation they sent themselves (R-3352; HR's own words of an exit stay withheld, <see cref="WithholdHrWords"/>). Every other restricted column stays withheld.
    /// </summary>
    private static readonly HashSet<string> OwnRestricted = new(StringComparer.Ordinal) { "hrm.location_evidence.position", "hrm.trail_points.position", "hrm.separations.reason_note", "hrm.separations.exit_reason_code" };

    /// <summary>Tables whose classed values describe another person (the relatives).</summary>
    private static readonly HashSet<string> OtherPersonTables = new(StringComparer.Ordinal) { "hrm.person_relations" };

    public string ModuleCode => "hrm";

    public IReadOnlyList<PersonalDataCategory> Categories => CategoryList;

    /// <summary>The categories, readable without a database (the architecture test keeps them in step with the data design).</summary>
    public static IReadOnlyList<PersonalDataCategory> CategoryList { get; } =
    [
        new(Application.Privacy.PrivacyRules.Identity, PersonalDataActions.Anonymise,
            ["hrm.persons", "hrm.person_identifiers", "hrm.employee_bank_accounts", "hrm.employment_statutory_registrations", "hrm.payslip_passwords", "hrm.kiosk_pins"], Application.Privacy.PrivacyRules.Identity),
        new(Contact, PersonalDataActions.Erase, ["hrm.person_contacts", "hrm.person_addresses"], Contact),
        new(Family, PersonalDataActions.Anonymise, ["hrm.person_relations", "hrm.nominations"], Family),
        new(Qualifications, PersonalDataActions.Erase, ["hrm.person_qualifications"], Qualifications),
        new(Documents, PersonalDataActions.Erase, ["hrm.employee_documents"], Documents),
        new(Requests, PersonalDataActions.Anonymise, ["hrm.change_requests", "hrm.service_requests"], Requests),
        new(EmploymentRecords, PersonalDataActions.Keep,
            ["hrm.employments", "hrm.employment_assignments", "hrm.employment_events", "hrm.contracts", "hrm.probation_records", "hrm.employee_letters", "hrm.strength_exceptions",
             "hrm.policy_audience", "hrm.policy_acknowledgements", "hrm.checklists", "hrm.checklist_items", "hrm.compliance_tasks", "hrm.separations", "hrm.person_duplicate_cases",
             "hrm.privacy_requests", "hrm.requisitions", "hrm.location_acknowledgements", "hrm.location_use_acknowledgements",
             // S1.81b (CR-199 Part B): who may be recorded, whom the company protects, a person's answers to the trail notice and a viewer's acceptance of the rules of use: the proof of
             // how the recording was allowed, kept with the employment.
             "hrm.trail_assignment_members", "hrm.trail_protected_members", "hrm.trail_acknowledgements", "hrm.trail_use_acknowledgements",
             // S1.73a (CR-149, R-957): an ID card row is a record of the employment (its number, dates and status) and is kept. Its PDF prints the name and photograph, so the
             // Identity erasure destroys the card files and revokes a card in force (review S1.73a M3, R-1353); the row then identifies nobody and its check answers revoked.
             "hrm.id_cards",
             // S1.73a (CR-149, R-955): a bulk update names the employees it changes and what it changed (FR-HRM-EMP-12), a record of their employment.
             "hrm.bulk_updates", "hrm.bulk_update_items",
             // S1.73a (CR-149): a restructure plan names positions and the people they hold at publication; a record of the organisation, kept with the employment history.
             "hrm.restructures", "hrm.restructure_steps",
             // S1.73b (CR-165, R-1275): the buddy of a new hire names two employments and the reason a buddy was replaced; a record of the employment, kept with its history.
             "hrm.onboarding_buddies"],
            EmploymentRecords, "privacy.keep.employment", AttributesIdentity: true),
        new(Time, PersonalDataActions.Keep,
            ["hrm.device_user_maps", "hrm.roster_lines", "hrm.optional_holiday_choices", "hrm.attendance_events", "hrm.attendance_days", "hrm.attendance_month_totals", "hrm.attendance_exceptions",
             "hrm.regularization_requests", "hrm.duty_requests", "hrm.overtime_entries", "hrm.attendance_penalties", "hrm.attendance_adjustments", "hrm.leave_ledger",
             "hrm.leave_requests", "hrm.leave_request_days", "hrm.site_applicability",
             // G25 (R-3780): a roster is placed by the user who planned it; the days of the people on it are hrm.roster_lines.
             "hrm.rosters",
             // S1.81b (CR-199 Part B, R-1944): when a trail ran and when it did not is a time record; where the person was is the category Trails.
             "hrm.trail_sessions", "hrm.trail_gaps",
             // S1.81a (CR-199 Part A): who a field journey assignment names is a record of how the time was watched over, kept with it; the stops are the evidence rows (Location).
             "hrm.field_journey_members", "hrm.field_journey_day_people",
             // S1.90 (R-2735): what a person worked on is a time record; so is which projects they could book on.
             "hrm.timesheets", "hrm.timesheet_entries", "hrm.timesheet_project_members"],
            Time, "privacy.keep.time", AttributesIdentity: true),
        // S1.67b (CR-154, R-1056; slice S1.67 item 15): field tasks have a category of their own. Who a task is for, what they submitted, the reminders raised for them and their
        // field-duty allowances are kept for the period set in hrm.privacy.retention.tasks (no default) and become anonymous with the identity; the task itself and its history are
        // exported with them (ExportTasksAsync). The evidence files of a task follow their own retention (hrm.tfa.evidence_retention_months, job hrm.task_evidence_purge), and the
        // positions of task events follow hrm.att.evidence_retention_months with the rest of the location evidence (the Location category of S1.64c).
        new(Tasks, PersonalDataActions.Keep, ["hrm.task_assignees", "hrm.task_submissions", "hrm.task_reminders", "hrm.field_duty_assignments"], Tasks, "privacy.keep.tasks", AttributesIdentity: true),

        // S1.72a (CR-161, R-1200; slice finding 12): employee-relations cases are restricted records kept as they are: the case, its team, its sealed notes and its stage
        // history are never erased or anonymised by the generic privacy tools, and the identity of a party or member waits for the period set in hrm.privacy.retention.cases
        // (no default). Part b adds "open cases are never purged", the closed-case retention with legal hold and the person's own submissions in their copy (never another
        // person's case content).
        // S1.72b (CR-166, R-1296): the actions decided cases propose and the case exports join the category; while a person is a party to a case that is not closed (or is on
        // legal hold) the category blocks the identity (HoldingsAsync), and the content of a closed case is destroyed by its own job (hrm.case_retention) after
        // hrm.erl.closed_case_retention_months. The person's copy holds the cases they raised themself with their own words, never another person's case content.
        new(Cases, PersonalDataActions.Keep, ["hrm.cases", "hrm.case_members", "hrm.case_notes", "hrm.case_stage_log", "hrm.case_actions", "hrm.case_exports"], Cases, "privacy.keep.cases", AttributesIdentity: true, Confidential: true),
        // S1.72c (CR-174, R-1451): the helpdesk is the person's own correspondence with HR: tickets, their sealed messages and ratings, the agents of a queue and the votes on
        // knowledge-base articles are kept for the period set in hrm.privacy.retention.helpdesk (no default) and become anonymous with the identity; the person's copy lists their
        // own tickets and messages (never an internal note).
        new(Helpdesk, PersonalDataActions.Keep,
            ["hrm.helpdesk_tickets", "hrm.helpdesk_messages", "hrm.helpdesk_ticket_links", "hrm.helpdesk_ratings", "hrm.helpdesk_queue_members", "hrm.kb_votes"],
            Helpdesk, "privacy.keep.helpdesk", AttributesIdentity: true),
        // S1.72c instalment 2 (CR-180, R-1551): who an announcement reached and acknowledged, who voted (never what they chose in an anonymous poll) and who a survey asked
        // are kept for hrm.privacy.retention.engagement (no default). Survey answers and anonymous votes hold no person and are not in any category.
        new(Engagement, PersonalDataActions.Keep,
            ["hrm.announcement_audience", "hrm.poll_receipts", "hrm.poll_votes", "hrm.survey_invites"],
            Engagement, "privacy.keep.engagement", AttributesIdentity: true),
        // S1.72d (CR-180, R-1565): custody history is kept for hrm.privacy.retention.assets (no default); the identity waits for it.
        new(Assets, PersonalDataActions.Keep,
            ["hrm.asset_issues", "hrm.asset_returns", "hrm.resource_assignments", "hrm.consumable_issues"],
            Assets, "privacy.keep.assets", AttributesIdentity: true),

        // S1.64c (R-980; slice item 15, FR-HRM-ATT-77, PRV-02, GHR-05): the evidence of a phone punch. Erasing it clears the kept position and grid cell (the verdict, distance
        // and times stay with the punch, as time records, FR-XM-05); its period is hrm.att.evidence_retention_months, counted from the end of the last employment. The daily
        // purge job clears positions earlier, from each punch's own retention day. The copy for the person decrypts their own positions (review S1.64b L3).
        new(Location, PersonalDataActions.Erase, ["hrm.location_evidence"], Location),

        // S1.81b (CR-199 Part B, R-1944): erasing clears the kept positions of the person's trails; the period is the company's trail retention in days, counted here in whole months from the end
        // of the last employment. The person's copy decrypts their own positions.
        new(Trails, PersonalDataActions.Erase, ["hrm.trail_points"], Trails),
        new(Payroll, PersonalDataActions.Keep,
            ["hrm.compensation_assignments", "hrm.pay_run_employees", "hrm.pay_inputs", "hrm.pay_results", "hrm.pay_result_lines", "hrm.retro_adjustments", "hrm.salary_holds",
             "hrm.tax_declarations", "hrm.previous_employer_income", "hrm.payslips", "hrm.payslip_deliveries", "hrm.final_settlements", "hrm.early_salary_releases", "hrm.loans", "hrm.loan_change_requests", "hrm.expense_claims", "hrm.card_statement_lines", "hrm.travel_requests",
             "hrm.increment_proposals", "hrm.benefit_enrollments", "hrm.provident_fund_accounts", "hrm.liability_accruals", "hrm.statutory_returns", "hrm.parallel_run_lines", "hrm.parallel_run_differences",
             "hrm.company_contribution_workers", "hrm.tax_elections", "hrm.taxpayer_class_records"],
            Payroll, "privacy.keep.payroll", AttributesIdentity: true),
        // G8: a claim names its person only through the enrolment, so it is exported and cleared by hand (ExportBenefitClaimsAsync, ClaimIds).
        new(BenefitClaims, PersonalDataActions.Anonymise, ["hrm.benefit_claims"], Payroll),
        new(Talent, PersonalDataActions.Keep,
            ["hrm.form_responses", "hrm.review_participants", "hrm.review_assignments", "hrm.goals", "hrm.session_enrollments", "hrm.learning_records", "hrm.training_requirements",
             "hrm.training_bonds",
             // S1.73c, S1.73d (R-1470, R-1480): calibration, talent grid, feedback, one-on-ones, improvement plans and successors are employment and talent records about a person.
             "hrm.calibration_adjustments", "hrm.talent_placements", "hrm.feedback_entries", "hrm.check_ins", "hrm.improvement_plans", "hrm.improvement_plan_items", "hrm.succession_candidates"],
            Talent, "privacy.keep.talent"),

        // S1.66a (CR-136, R-691): a candidate is not a person of HR; the candidate's own id is the data subject of these rows, so an employee's privacy request never
        // reaches them. S1.66c (CR-160, R-1175): recruitment's retention and erasure (BR-12) are their own path, CandidateRetention (job hrm.rec_retention, the careers page's
        // erasure and POST /api/hrm/recruitment/candidates/{id}/erase), which clears these tables as the slice describes; the category stays Keep for an employee's request.
        new(Recruitment, PersonalDataActions.Keep, ["hrm.candidates", "hrm.candidate_accounts", "hrm.candidate_consents", "hrm.applications", "hrm.application_answers", "hrm.application_files",
                "hrm.application_stage_history", "hrm.interviews", "hrm.interview_panel", "hrm.scorecards", "hrm.scorecard_scores", "hrm.assessments", "hrm.reference_checks",
                "hrm.offers", "hrm.offer_lines", "hrm.requisition_hires", "hrm.talent_pool_members"], Recruitment, "privacy.keep.recruitment"),
    ];

    // ------------------------------------------------------------------ export

    public async Task<PersonalDataSection> ExportAsync(PersonalDataSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var ct = cancellationToken;
        var encryptor = await keys.GetAsync(ct).ConfigureAwait(false);
        var tables = new List<PersonalDataTable>();
        foreach (var category in Categories)
        {
            foreach (var table in category.Tables)
            {
                var located = Locate(table);
                if (located is null)
                {
                    continue;
                }

                var rows = await RowsAsync(located.Value, subject, ct).ConfigureAwait(false);
                if (table == "hrm.separations")
                {
                    rows = [.. rows.Where(r => MyExitRules.Shown(SentBy(r, subject), Text(r, "status") ?? string.Empty))]; // R-1754: a recorded exit is not in the copy before it is accepted
                }
                else if (table == "hrm.employee_letters")
                {
                    rows = [.. rows.Where(r => Text(r, "status") is LetterStatuses.Issued or LetterStatuses.Acknowledged)]; // the letters the person has been given, as on their page (R-3525)
                    foreach (var row in rows)
                    {
                        await ShowLetterAsync(row, ct).ConfigureAwait(false);
                    }
                }

                if (rows.Count == 0)
                {
                    continue;
                }

                var withheld = new Dictionary<string, string>(StringComparer.Ordinal);
                var bytea = ByteaColumns(table);
                var toldOutcomes = table == "hrm.probation_records" ? await ToldProbationsAsync(rows, ct).ConfigureAwait(false) : [];
                foreach (var row in rows.Take(RowLimit))
                {
                    if (table == "hrm.separations")
                    {
                        WithholdHrWords(row, SentBy(row, subject), subject, withheld);
                    }
                    else if (table == "hrm.employment_events" && Text(row, "kind") is "separation" or "confirmation")
                    {
                        Withhold(row, withheld, "notes"); // the exit's note and the probation's comments are copied to these events (review C1)
                    }
                    else if (table == "hrm.probation_records")
                    {
                        Withhold(row, withheld, ProposalColumns);
                        if (!toldOutcomes.Contains(Text(row, "id")!))
                        {
                            Withhold(row, withheld, "status", "decision_date");
                        }
                    }
                    else if (table == "hrm.privacy_requests")
                    {
                        // Read as raw rows, so a plan stored before S1.93 is made neutral here as every other reader sees it (R-2844, R-2852).
                        Application.Privacy.PrivacyPlanText.Neutral(row["plan"]);
                        Application.Privacy.PrivacyPlanText.Neutral(row["outcome"]);
                    }

                    Shape(table, located.Value.Audit, row, bytea, encryptor, withheld);
                    if (table == "hrm.form_responses" && row["context_type"]?.GetValue<string>() == Erp.Hrm.Contracts.Forms.FormValues.ContextExit)
                    {
                        // S1.71c (FR-HRM-ONB-05, R-1742): what a leaver answered in the exit form is HR's alone; the copy says that a form was sent, never what was in it.
                        row.Remove("answers");
                        row.Remove("score");
                        withheld["exit_answers"] = PersonalDataWithheld.Restricted;
                    }
                }

                if (OwnAnswersOnly.ContainsKey(table))
                {
                    withheld["answers_of_others"] = PersonalDataWithheld.OthersAnswers;
                }

                tables.Add(new PersonalDataTable(table, category.Code, [.. rows.Take(RowLimit)], withheld, rows.Count > RowLimit));
            }
        }

        tables.AddRange(await ExportTasksAsync(subject, ct).ConfigureAwait(false));
        tables.AddRange(await ExportCasesAsync(subject, encryptor, ct).ConfigureAwait(false));
        tables.AddRange(await ExportBenefitClaimsAsync(subject, ct).ConfigureAwait(false));
        return new PersonalDataSection(ModuleCode, tables);
    }

    /// <summary>The kept values of a letter as its reader sees them (R-3523).</summary>
    private async Task ShowLetterAsync(JsonObject row, CancellationToken ct)
    {
        if (row["data"] is JsonObject data && row["issued_at"] is JsonValue at && at.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out var issued))
        {
            LetterRules.Show(data, null, await letterTypes.TellsComingRaiseAsync(Text(row, "letter_type") ?? string.Empty, ct).ConfigureAwait(false), DateOnly.FromDateTime(issued.UtcDateTime));
        }
    }

    /// <summary>Whether the person sent this separation themself (<see cref="MyExitRules.SentByPerson"/>, any of their users).</summary>
    private static bool SentBy(JsonObject row, PersonalDataSubject subject) =>
        Guid.TryParse(Text(row, "created_by"), out var by) && subject.UserIds.Contains(by) && MyExitRules.SentByPerson(Text(row, "kind") ?? string.Empty, by, by);

    /// <summary>What HR wrote about an exit is named as withheld, never copied (R-1754): the note unless the person wrote it, the reason unless only the person touched the row, the waiver always.</summary>
    private static void WithholdHrWords(JsonObject row, bool sent, PersonalDataSubject subject, Dictionary<string, string> withheld)
    {
        var untouched = sent && Guid.TryParse(Text(row, "updated_by"), out var last) && subject.UserIds.Contains(last);
        Withhold(row, withheld, "shortfall_waived_reason");
        Withhold(row, withheld, [.. new[] { sent ? null : "reason_note", untouched ? null : "exit_reason_code" }.OfType<string>()]);
    }

    /// <summary>What a manager proposed about a probation, and the request it went with: always the manager's and HR's, decided or not.</summary>
    private static readonly string[] ProposalColumns = ["proposed_outcome", "proposed_extension_to", "proposal_comments", "proposed_by", "proposed_at", "workflow_instance_id", "review_form_response_id"];

    /// <summary>
    /// The probations whose outcome the person knows: confirmed, or not confirmed once the exit it started is shown to them (<see cref="MyExitRules.Shown"/>). Of every other one, still running
    /// ones included, the copy withholds the state, so that a withheld state never means "not confirmed" (review C1, R-1754).
    /// </summary>
    private async Task<HashSet<string>> ToldProbationsAsync(List<JsonObject> rows, CancellationToken ct)
    {
        var ended = rows.Where(r => Text(r, "status") == "not_confirmed").Select(r => Guid.Parse(Text(r, "id")!)).ToList();
        var exits = ended.Count == 0 ? [] : await db.Set<Separation>().AsNoTracking().Where(s => s.SourceProbationId != null && ended.Contains(s.SourceProbationId.Value))
            .Select(s => new { s.SourceProbationId, s.Status }).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(r => Text(r, "status") == "confirmed").Select(r => Text(r, "id")!),
            .. exits.Where(s => MyExitRules.Shown(sentByPerson: false, s.Status)).Select(s => s.SourceProbationId!.Value.ToString())];
    }

    private static void Withhold(JsonObject row, Dictionary<string, string> withheld, params string[] columns)
    {
        foreach (var column in columns)
        {
            if (row.Remove(column))
            {
                withheld[column] = PersonalDataWithheld.Restricted;
            }
        }
    }

    private static string? Text(JsonObject row, string column) => row[column] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// The tasks the person is or was an assignee of (their number, title, status, dates and rework count; the instructions are the assigner's words, not the person's) and
    /// the history rows the person wrote themself (a status they set, a progress note, a comment): both belong to the <c>tasks</c> category (S1.67b, R-1056, FR-HRM-TFA-62). What
    /// others wrote is not exported.
    /// </summary>
    private async Task<List<PersonalDataTable>> ExportTasksAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var tables = new List<PersonalDataTable>();
        var tasks = await ReadAsync("""
            select jsonb_build_object('task_no', t.task_no, 'title', t.title, 'status', t.status, 'priority', t.priority, 'due_at', t.due_at, 'created_at', t.created_at,
                   'completed_at', t.completed_at, 'closed_at', t.closed_at, 'closure_reason', t.closure_reason, 'rework_count', t.rework_count)::text
            from hrm.tasks t
            where exists (select 1 from hrm.task_assignees a where a.task_id = t.id and a.employment_id = any($1))
            order by t.created_at, t.id
            """, r => (JsonObject)JsonNode.Parse(r.GetString(0))!, ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false);
        if (tasks.Count > 0)
        {
            tables.Add(new PersonalDataTable("hrm.tasks", Tasks, [.. tasks.Take(RowLimit)], new Dictionary<string, string>(StringComparer.Ordinal), tasks.Count > RowLimit));
        }

        if (subject.UserIds.Count > 0)
        {
            var activity = await ReadAsync("""
                select jsonb_build_object('task_no', t.task_no, 'kind', a.kind, 'captured_at', a.captured_at, 'from_status', a.from_status, 'to_status', a.to_status,
                       'reason', a.reason, 'comment', a.comment, 'work_minutes', a.work_minutes)::text
                from hrm.task_activity a join hrm.tasks t on t.id = a.task_id
                where a.actor_user_id = any($1) and a.visibility = 'all'
                order by a.captured_at, a.id
                """, r => (JsonObject)JsonNode.Parse(r.GetString(0))!, ct, subject.UserIds.ToArray()).ConfigureAwait(false);
            if (activity.Count > 0)
            {
                tables.Add(new PersonalDataTable("hrm.task_activity", Tasks, [.. activity.Take(RowLimit)], new Dictionary<string, string>(StringComparer.Ordinal), activity.Count > RowLimit));
            }
        }

        return tables;
    }

    /// <summary>
    /// The employee-relations cases the person raised themself (S1.72b Build item 12, finding 12): number, kind, status, dates and their own summary, decrypted (their
    /// own words). Never the team's notes, the decision's reasons, the team or a case about the person raised by someone else (another person's case content).
    /// </summary>
    private async Task<List<PersonalDataTable>> ExportCasesAsync(PersonalDataSubject subject, IFieldEncryptor encryptor, CancellationToken ct)
    {
        if (subject.UserIds.Count == 0)
        {
            return [];
        }

        var users = subject.UserIds.ToList();
        var raised = await db.Set<Case>().AsNoTracking().Where(c => c.Source == "employee" && c.OpenedBy != null && users.Contains(c.OpenedBy.Value)).OrderBy(c => c.OpenedAt).ThenBy(c => c.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        if (raised.Count == 0)
        {
            return [];
        }

        var rows = raised.Select(c => new JsonObject
        {
            ["case_no"] = c.CaseNo,
            ["kind"] = c.Kind,
            ["status"] = c.Status,
            ["opened_at"] = c.OpenedAt,
            ["closed_at"] = c.ClosedAt,
            ["summary"] = c.PurgedAt is null ? Encoding.UTF8.GetString(encryptor.Decrypt(c.Summary, Erp.Hrm.Contracts.Relations.CaseNames.SummaryPurpose)) : null,
        }).ToList();
        return [new PersonalDataTable("hrm.cases", Cases, [.. rows.Take(RowLimit)], new Dictionary<string, string>(StringComparer.Ordinal) { ["notes"] = PersonalDataWithheld.Restricted }, rows.Count > RowLimit)];
    }

    /// <summary>
    /// The person's own claims under benefit plans, as their own page shows them: number, plan, date, amounts, decision with its reason and payment. The covered relative is named by the kind of relation only (another
    /// person's data), and why payroll moved a payment is withheld (somebody else's words).
    /// </summary>
    private async Task<List<PersonalDataTable>> ExportBenefitClaimsAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var employments = subject.EmploymentIds.ToList();
        var found = await (from c in db.Set<BenefitClaim>().AsNoTracking()
                           join e in db.Set<BenefitEnrollment>().AsNoTracking() on c.EnrollmentId equals e.Id
                           join p in db.Set<BenefitPlan>().AsNoTracking() on e.PlanId equals p.Id
                           where employments.Contains(e.EmploymentId)
                           orderby c.ClaimDate, c.Id
                           select new
                           {
                               Claim = c, p.Code, p.CurrencyCode,
                               Relation = db.Set<PersonRelation>().Where(r => r.Id == c.PatientRelationId).Select(r => r.Relation).FirstOrDefault(),
                           }).Take(RowLimit + 1).ToListAsync(ct).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return [];
        }

        var rows = found.Take(RowLimit).Select(f => new JsonObject
        {
            ["claim_no"] = Application.Compensation.BenefitRules.ClaimNo(f.Claim.Id), ["plan"] = f.Code, ["claim_date"] = f.Claim.ClaimDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["patient"] = f.Claim.PatientRelationId is null ? "self" : f.Relation, ["currency_code"] = f.CurrencyCode.Trim(), ["amount_claimed"] = f.Claim.AmountClaimed, ["amount_approved"] = f.Claim.AmountApproved,
            ["status"] = f.Claim.Status, ["decided_at"] = f.Claim.DecidedAt, ["decision_reason"] = f.Claim.DecisionReason, ["paid_at"] = f.Claim.PaidAt, ["payment_reference"] = f.Claim.PaymentReference,
            ["receipts"] = f.Claim.FileIds.Length,
        }).ToList();
        return [new PersonalDataTable("hrm.benefit_claims", BenefitClaims, rows, new Dictionary<string, string>(StringComparer.Ordinal) { ["payment_moved_reason"] = PersonalDataWithheld.OtherPerson }, found.Count > RowLimit)];
    }

    /// <summary>The person's claims under benefit plans: they are found through the enrolment.</summary>
    private IQueryable<BenefitClaim> ClaimsOf(PersonalDataSubject subject)
    {
        var employments = subject.EmploymentIds.ToList();
        return db.Set<BenefitClaim>().Where(c => db.Set<BenefitEnrollment>().Any(e => e.Id == c.EnrollmentId && employments.Contains(e.EmploymentId)));
    }

    /// <summary>Every receipt of the person's claims that still exists: attached to a claim, or named by one that was decided.</summary>
    private async Task<IReadOnlyList<PersonalFile>> ReceiptsAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var claims = await ClaimsOf(subject).AsNoTracking().Select(c => new { c.Id, c.FileIds }).ToListAsync(ct).ConfigureAwait(false);
        return claims.Count == 0 ? [] : await files.ListAsync([.. claims.Select(c => c.Id)], [.. claims.SelectMany(c => c.FileIds)], ct).ConfigureAwait(false);
    }

    /// <summary>Withholds or decrypts the columns of one exported row (the rules in the class summary).</summary>
    private static void Shape(string table, AuditedTable audit, JsonObject row, HashSet<string> bytea, IFieldEncryptor encryptor, Dictionary<string, string> withheld)
    {
        foreach (var column in row.Select(p => p.Key).ToList())
        {
            var fieldClass = audit.ClassOf(column);
            var key = table + "." + column;
            string? reason = null;
            if (OtherPersonColumns.Contains(column) || OtherPersonColumns.Contains(key))
            {
                reason = PersonalDataWithheld.OtherPerson;
            }
            else if (fieldClass == "restricted" && !OwnRestricted.Contains(key))
            {
                reason = PersonalDataWithheld.Restricted;
            }
            else if (fieldClass is "personal" && OtherPersonTables.Contains(table))
            {
                reason = PersonalDataWithheld.OtherPerson;
            }
            else if (bytea.Contains(column))
            {
                if (column.EndsWith("_hmac", StringComparison.Ordinal))
                {
                    reason = PersonalDataWithheld.LookupCode;
                }
                else if (SecretColumns.Contains(key) || fieldClass is null)
                {
                    reason = PersonalDataWithheld.Secret;
                }
                else if (row[column] is JsonValue value && value.TryGetValue<string>(out var hex) && hex.StartsWith("\\x", StringComparison.Ordinal))
                {
                    try
                    {
                        row[column] = Encoding.UTF8.GetString(encryptor.Decrypt(Convert.FromHexString(hex.AsSpan(2)), key));
                    }
                    catch (CryptographicException)
                    {
                        reason = UnreadableValue;
                    }
                }
            }

            if (reason is not null)
            {
                row.Remove(column);
                withheld[column] = reason;
            }
        }
    }

    // ------------------------------------------------------------------ holdings

    public async Task<IReadOnlyList<PersonalDataHolding>> HoldingsAsync(PersonalDataSubject subject, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var ct = cancellationToken;
        var holdings = new List<PersonalDataHolding>();
        foreach (var category in Categories)
        {
            var count = category.Code switch
            {
                Application.Privacy.PrivacyRules.Identity => await CountAsync("select count(*) from hrm.persons where id = any($1) and anonymised_at is null", ct, subject.PersonIds.ToArray()).ConfigureAwait(false),
                Family => await CountAsync($"select count(*) from hrm.person_relations where person_id = any($1) and full_name <> '{ErasedName}'", ct, subject.PersonIds.ToArray()).ConfigureAwait(false),
                Location => await CountAsync("select count(*) from hrm.location_evidence where employment_id = any($1) and position is not null", ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false),
                Trails => await CountAsync("select count(*) from hrm.trail_points where employment_id = any($1) and position is not null", ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false),
                Documents => await CountAsync("select count(*) from hrm.employee_documents where employment_id = any($1) and status <> 'removed'", ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false),
                // S1.72a review M6 (R-1200): the cases a person is a party to and their memberships of case teams, so their identity waits for the case period.
                Cases => await CountAsync("""
                    select (select count(*) from hrm.cases where complainant_employment_id = any($1) or respondent_employment_id = any($1))
                         + (select count(*) from hrm.case_members where user_id = any($2) or employment_id = any($1))
                    """, ct, subject.EmploymentIds.ToArray(), subject.UserIds.ToArray()).ConfigureAwait(false),
                Requests => await CountAsync("""
                    select (select count(*) from hrm.change_requests where employment_id = any($1) and not (proposed ? 'erased'))
                         + (select count(*) from hrm.service_requests where employment_id = any($1) and not (details ? 'erased'))
                    """, ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false),
                BenefitClaims => await ClaimsOf(subject).CountAsync(c => c.DecisionReason != null || c.PaymentMovedReason != null, ct).ConfigureAwait(false) + (await ReceiptsAsync(subject, ct).ConfigureAwait(false)).Count,
                _ => await CountTablesAsync(category.Tables, subject, ct).ConfigureAwait(false),
            };
            if (category.Code == Cases && count > 0
                && await CountAsync("""
                    select count(*) from hrm.cases where (complainant_employment_id = any($1) or respondent_employment_id = any($1))
                       and (status not in ('closed', 'withdrawn') or legal_hold_at is not null)
                    """, ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false) > 0)
            {
                // S1.72b (Build item 12, finding 12): an open case is never purged and never loses its parties: the identity waits until it is closed and released.
                holdings.Add(new PersonalDataHolding(category.Code, count, CaseOpen));
                continue;
            }

            if (count > 0)
            {
                holdings.Add(new PersonalDataHolding(category.Code, count));
            }
        }

        return holdings;
    }

    /// <summary>The ids of the records that may own files (attachment owner types the module registers) plus the files its rows name, for the legal-hold check.</summary>
    public async Task<(IReadOnlyList<Guid> Owners, IReadOnlyList<Guid> Files)> FileReferencesAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var ownerTypes = owners.Select(o => o.OwnerType).Where(t => t.StartsWith("hrm.", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var ids = new List<Guid>();
        foreach (var table in Categories.SelectMany(c => c.Tables).Where(ownerTypes.Contains))
        {
            if (Locate(table) is { } located)
            {
                var sql = $"select id from {located.Table} where {located.Column} = any($1)";
                ids.AddRange(await ReadAsync(sql, r => r.GetGuid(0), ct, Ids(located, subject)).ConfigureAwait(false));
            }
        }

        // Employments own files too (the vault requests and other HR uploads name the employment) and so do the person rows.
        ids.AddRange(subject.EmploymentIds);
        ids.AddRange(subject.PersonIds);
        ids.AddRange(await ClaimsOf(subject).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false)); // the receipts of the person's claims
        var named = await ReadAsync("""
            select photo_file_id from hrm.persons where id = any($1) and photo_file_id is not null
            union all select file_id from hrm.person_identifiers where person_id = any($1) and file_id is not null
            union all select file_id from hrm.person_qualifications where person_id = any($1) and file_id is not null
            union all select file_id from hrm.employee_documents where employment_id = any($2) and file_id is not null
            union all select unnest(file_ids) from hrm.change_requests where employment_id = any($2)
            union all select file_id from hrm.id_cards where employment_id = any($2) and file_id is not null
            union all select unnest(c.file_ids) from hrm.benefit_claims c join hrm.benefit_enrollments e on e.id = c.enrollment_id where e.employment_id = any($2)
            """, r => r.GetGuid(0), ct, subject.PersonIds.ToArray(), subject.EmploymentIds.ToArray()).ConfigureAwait(false);
        return (ids, named);
    }

    // ------------------------------------------------------------------ erasure

    public async Task<IReadOnlyList<PersonalDataErased>> EraseAsync(PersonalDataSubject subject, IReadOnlyCollection<string> categories, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(categories);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var ct = cancellationToken;
        var done = new List<PersonalDataErased>();
        var encryptor = await keys.GetAsync(ct).ConfigureAwait(false);
        var employments = subject.EmploymentIds.ToArray();

        // Files first (each committed on its own by the kernel, held ones left), then the rows: a second run finishes what a failed one left.
        foreach (var code in new[] { Contact, Family, Qualifications, Documents, Requests, Location, Trails, BenefitClaims, Application.Privacy.PrivacyRules.Identity }.Where(categories.Contains))
        {
            var fileIds = code switch
            {
                Qualifications => await ReadAsync("select file_id from hrm.person_qualifications where person_id = any($1) and file_id is not null", r => r.GetGuid(0), ct, subject.PersonIds.ToArray()).ConfigureAwait(false),
                Documents => [.. (await files.ListAsync(
                        await ReadAsync("select id from hrm.employee_documents where employment_id = any($1)", r => r.GetGuid(0), ct, employments).ConfigureAwait(false),
                        await ReadAsync("select file_id from hrm.employee_documents where employment_id = any($1) and file_id is not null", r => r.GetGuid(0), ct, employments).ConfigureAwait(false), ct).ConfigureAwait(false))
                    .Select(f => f.Id)],
                BenefitClaims => [.. (await ReceiptsAsync(subject, ct).ConfigureAwait(false)).Select(f => f.Id)],
                Requests => [.. (await files.ListAsync( // G14: the files of change and HR requests, also those no row names yet
                        await ReadAsync("select id from hrm.change_requests where employment_id = any($1) union all select id from hrm.service_requests where employment_id = any($1)", r => r.GetGuid(0), ct, employments).ConfigureAwait(false),
                        await ReadAsync("select unnest(file_ids) from hrm.change_requests where employment_id = any($1)", r => r.GetGuid(0), ct, employments).ConfigureAwait(false), ct).ConfigureAwait(false))
                    .Select(f => f.Id)],
                // The ID-card PDFs print the name and photograph (review S1.73a M3): destroyed with the identity; a held one stays, as every held file does.
                Application.Privacy.PrivacyRules.Identity => [.. await ReadAsync("""
                    select photo_file_id from hrm.persons where id = any($1) and photo_file_id is not null
                    union all select file_id from hrm.person_identifiers where person_id = any($1) and file_id is not null
                    union all select file_id from hrm.id_cards where employment_id = any($2) and file_id is not null
                    """, r => r.GetGuid(0), ct, subject.PersonIds.ToArray(), employments).ConfigureAwait(false),
                    // G14: a paper attached to a helpdesk ticket names its person; it goes with the identity (the ticket's sealed text is kept, R-1451).
                    .. (await files.ListAsync(
                        await ReadAsync("select id from hrm.helpdesk_tickets where requester_employment_id = any($1)", r => r.GetGuid(0), ct, employments).ConfigureAwait(false), [], ct).ConfigureAwait(false)).Select(f => f.Id),
                    .. await PersonsOwnFilesAsync(subject, ct).ConfigureAwait(false)],
                _ => [],
            };
            var destroyed = fileIds.Count == 0 ? [] : await files.DestroyAsync(fileIds, reason, subject.ActorId, ct).ConfigureAwait(false);
            var (deleted, anonymised) = await EraseRowsAsync(code, subject, encryptor, ct).ConfigureAwait(false);
            done.Add(new PersonalDataErased(code, deleted + destroyed.Count, anonymised));
        }

        return done;
    }

    /// <summary>
    /// The files that go with the identity although the record they belong to is kept (X3, R-3346): every photo the person ever added, not only the one in use, and the papers handed in with requests about their
    /// time. The receipts of expense claims stay with the claim (<c>privacy.keep.payroll</c> says so, checklist D2).
    /// </summary>
    private async Task<IReadOnlyList<Guid>> PersonsOwnFilesAsync(PersonalDataSubject subject, CancellationToken ct)
    {
        var requests = await ReadAsync("""
            select id from hrm.duty_requests where employment_id = any($1)
            union all select id from hrm.regularization_requests where employment_id = any($1)
            union all select id from hrm.leave_requests where employment_id = any($1)
            """, r => r.GetGuid(0), ct, subject.EmploymentIds.ToArray()).ConfigureAwait(false);
        return [.. (await files.ListAsync([.. subject.PersonIds, .. requests], [], ct).ConfigureAwait(false)).Where(f => FilesOfTheIdentity.Contains(f.OwnerType)).Select(f => f.Id)];
    }

    private static readonly HashSet<string> FilesOfTheIdentity = new(StringComparer.Ordinal)
    {
        Application.SelfService.PersonPhotoNames.OwnerType, AttendanceRequestEvents.DutyOwnerType, AttendanceRequestEvents.RegularizationOwnerType, Leave.LeaveWorkflowValues.OwnerType,
    };

    private async Task<(int Deleted, int Anonymised)> EraseRowsAsync(string code, PersonalDataSubject subject, IFieldEncryptor encryptor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var actor = subject.ActorId;
        var persons = subject.PersonIds.ToList();
        var employments = subject.EmploymentIds.ToList();
        var (deleted, anonymised) = (0, 0);
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            (deleted, anonymised) = (0, 0);
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            switch (code)
            {
                case Contact:
                    var contacts = await db.Set<PersonContact>().Where(c => persons.Contains(c.PersonId)).ToListAsync(ct).ConfigureAwait(false);
                    var addresses = await db.Set<PersonAddress>().Where(a => persons.Contains(a.PersonId)).ToListAsync(ct).ConfigureAwait(false);
                    db.RemoveRange(contacts);
                    db.RemoveRange(addresses);
                    deleted = contacts.Count + addresses.Count;
                    break;
                case Qualifications:
                    var qualifications = await db.Set<PersonQualification>().Where(q => persons.Contains(q.PersonId)).ToListAsync(ct).ConfigureAwait(false);
                    db.RemoveRange(qualifications);
                    deleted = qualifications.Count;
                    break;
                case Family:
                    foreach (var r in await db.Set<PersonRelation>().Where(r => persons.Contains(r.PersonId) && r.FullName != ErasedName).ToListAsync(ct).ConfigureAwait(false))
                    {
                        r.FullName = ErasedName;
                        r.DateOfBirth = YearOnly(r.DateOfBirth);
                        r.Gender = null;
                        r.Identifier = null;
                        r.Phone = null;
                        EmploymentApplier.Bump(r, now, actor);
                        anonymised++;
                    }

                    break;
                case Documents:
                    foreach (var d in await db.Set<EmployeeDocument>().Where(d => employments.Contains(d.EmploymentId) && d.Status != "removed").ToListAsync(ct).ConfigureAwait(false))
                    {
                        d.Status = "removed";
                        d.Title = null;
                        d.RequestNote = null;
                        d.RejectedReason = null;
                        EmploymentApplier.Bump(d, now, actor);
                        deleted++;
                    }

                    break;
                case Requests:
                    foreach (var r in await db.Set<ChangeRequest>().Where(r => employments.Contains(r.EmploymentId)).ToListAsync(ct).ConfigureAwait(false))
                    {
                        if (r.Proposed.RootElement.ValueKind == JsonValueKind.Object && r.Proposed.RootElement.TryGetProperty("erased", out _))
                        {
                            continue;
                        }

                        r.Proposed = JsonDocument.Parse("{\"erased\": true}");
                        r.CurrentSnapshot = JsonDocument.Parse("{\"erased\": true}");
                        r.FileIds = [];
                        EmploymentApplier.Bump(r, now, actor);
                        anonymised++;
                    }

                    foreach (var r in await db.Set<ServiceRequest>().Where(r => employments.Contains(r.EmploymentId)).ToListAsync(ct).ConfigureAwait(false))
                    {
                        if (r.Details.RootElement.ValueKind == JsonValueKind.Object && r.Details.RootElement.TryGetProperty("erased", out _))
                        {
                            continue;
                        }

                        r.Details = JsonDocument.Parse("{\"erased\": true}");
                        EmploymentApplier.Bump(r, now, actor);
                        anonymised++;
                    }

                    break;
                case BenefitClaims:
                    // The database rule of claims lets this transaction clear the texts and the list of receipts and nothing else; a receipt under a legal hold stays, and so does its name.
                    await db.Database.ExecuteSqlInterpolatedAsync($"select set_config('erp.privacy_erasure', 'on', true)", ct).ConfigureAwait(false);
                    var held = (await ReceiptsAsync(subject, ct).ConfigureAwait(false)).Select(f => f.Id).ToHashSet();
                    foreach (var c in await ClaimsOf(subject).Where(c => c.DecisionReason != null || c.PaymentMovedReason != null || c.FileIds.Length > 0).ToListAsync(ct).ConfigureAwait(false))
                    {
                        c.DecisionReason = null;
                        c.PaymentMovedReason = null;
                        c.FileIds = [.. c.FileIds.Where(held.Contains)];
                        EmploymentApplier.Bump(c, now, actor);
                        anonymised++;
                    }

                    break;
                case Location:
                    // R-980: the kept positions are cleared (database rule hrm.tg_location_evidence_purge: once, nothing else changes); the punch's verdict stays.
                    var ids = employments.ToArray();
                    anonymised = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        update hrm.location_evidence set position = null, grid_cell = null, purged_at = {now}, purge_reason = 'erasure'
                        where employment_id = any({ids}) and position is not null and purged_at is null
                        """, ct).ConfigureAwait(false);
                    break;
                case Trails:
                    // S1.81b: the kept positions of the person's trails (database rule hrm.tg_trail_points_rules: once, nothing else changes); the sessions keep their times and counts.
                    var walked = employments.ToArray();
                    anonymised = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        update hrm.trail_points set position = null, purged_at = {now}, purge_reason = 'erasure'
                        where employment_id = any({walked}) and position is not null
                        """, ct).ConfigureAwait(false);
                    break;
                case Application.Privacy.PrivacyRules.Identity:
                    anonymised = await AnonymiseIdentityAsync(subject, encryptor, now, ct).ConfigureAwait(false);
                    anonymised += await EmploymentApplier.EndIdCardsAsync(db, employments, Application.Employments.IdCardEndReasons.IdentityErased, now, actor, ct).ConfigureAwait(false);
                    var passwords = await db.Set<PayslipPassword>().Where(p => employments.Contains(p.EmploymentId)).ToListAsync(ct).ConfigureAwait(false);
                    db.RemoveRange(passwords);
                    var pins = await db.Set<KioskPin>().Where(p => employments.Contains(p.EmploymentId)).ToListAsync(ct).ConfigureAwait(false);
                    db.RemoveRange(pins); // G21 (R-3409)
                    deleted = passwords.Count + pins.Count;
                    break;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            anonymised += await EraseCopiesAsync(code, employments, persons, actor, tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        return (deleted, anonymised);
    }

    /// <summary>
    /// The approval types whose requests repeat a person's own values, and the category they are erased with (X3, R-3346). A type of HR that gets a field of the class personal or restricted is added
    /// here (test <c>ErasureCopyTests</c>).
    /// </summary>
    internal static IReadOnlyDictionary<string, string> RequestCopies { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Application.SelfService.SelfServiceNames.ChangeDocumentType] = Requests,
        [Erp.Hrm.Contracts.Attendance.LocationNames.ExceptionDocumentType] = Application.Privacy.PrivacyRules.Identity,
    };

    /// <summary>What approval requests and held changes repeat of the erased records goes with them, in the same transaction (R-3346).</summary>
    private async Task<int> EraseCopiesAsync(string code, List<Guid> employments, List<Guid> persons, Guid actor, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, CancellationToken ct)
    {
        List<Guid> documents;
        List<Guid> held;
        switch (code)
        {
            case Requests:
                documents = await db.Set<ChangeRequest>().AsNoTracking().Where(r => employments.Contains(r.EmploymentId)).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
                held = [];
                break;
            case Application.Privacy.PrivacyRules.Identity:
                documents = await db.Set<AttendanceException>().AsNoTracking().Where(x => employments.Contains(x.EmploymentId) && x.WorkflowInstanceId != null).Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
                held = [.. employments, .. persons]; // a waiting or decided change of bank accounts carries the title of the account
                break;
            default:
                return 0;
        }

        return await copies.EraseAsync(documents, held, actor, tx.GetDbTransaction(), ct).ConfigureAwait(false);
    }

    private async Task<int> AnonymiseIdentityAsync(PersonalDataSubject subject, IFieldEncryptor encryptor, DateTimeOffset now, CancellationToken ct)
    {
        var actor = subject.ActorId;
        var employments = subject.EmploymentIds.ToList();
        var count = 0;
        var persons = subject.PersonIds.ToList();
        var rows = await db.Set<Person>().Where(p => persons.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0 || rows.TrueForAll(p => p.AnonymisedAt is not null))
        {
            return 0; // done before: the whole identity is anonymised in one transaction
        }

        foreach (var row in rows.Where(p => p.AnonymisedAt is null))
        {
            row.FirstName = ErasedName;
            row.MiddleName = null;
            row.LastName = null;
            row.NameLocal = null;
            row.FatherOrSpouseName = null;
            row.DateOfBirth = YearOnly(row.DateOfBirth);
            row.MaritalStatus = null;
            row.Religion = null;
            row.PhotoFileId = null;
            row.Custom = JsonDocument.Parse("{}");
            row.AnonymisedAt = now;
            EmploymentApplier.Bump(row, now, actor);
            count++;
        }

        byte[] Erased(string purpose) => encryptor.Encrypt("erased"u8, purpose);
        foreach (var i in await db.Set<PersonIdentifier>().Where(i => persons.Contains(i.PersonId)).ToListAsync(ct).ConfigureAwait(false))
        {
            i.Value = Erased("hrm.person_identifiers.value");
            i.ValueHmac = RandomNumberGenerator.GetBytes(32); // unique and meaningless: the old number can no longer be found
            i.ValueLast4 = null;
            i.IssueDate = null;
            i.ExpiryDate = null;
            i.FileId = null;
            EmploymentApplier.Bump(i, now, actor);
            count++;
        }

        foreach (var a in await db.Set<EmployeeBankAccount>().Where(a => employments.Contains(a.EmploymentId)).ToListAsync(ct).ConfigureAwait(false))
        {
            a.AccountTitle = ErasedName;
            if (a.AccountNumber is not null)
            {
                a.AccountNumber = Erased("hrm.employee_bank_accounts.account_number");
                a.AccountNumberHmac = RandomNumberGenerator.GetBytes(32);
            }

            if (a.Iban is not null)
            {
                a.Iban = Erased("hrm.employee_bank_accounts.iban");
                a.IbanHmac = RandomNumberGenerator.GetBytes(32);
            }

            EmploymentApplier.Bump(a, now, actor);
            count++;
        }

        foreach (var s in await db.Set<EmploymentStatutoryRegistration>().Where(s => employments.Contains(s.EmploymentId) && s.RegistrationNo != null).ToListAsync(ct).ConfigureAwait(false))
        {
            s.RegistrationNo = null;
            s.RegistrationNoHmac = null;
            EmploymentApplier.Bump(s, now, actor);
            count++;
        }

        return count;
    }

    /// <summary>A birth date keeps its year only (the first of January), so age bands stay right and the day no longer identifies the person.</summary>
    internal static DateOnly? YearOnly(DateOnly? date) => date is { } d ? new DateOnly(d.Year, 1, 1) : null;

    // ------------------------------------------------------------------ helpers

    private readonly record struct Located(string Table, string Column, bool IsPerson, AuditedTable Audit);

    [GeneratedRegex("^[a-z_]+\\.[a-z_]+$")]
    private static partial Regex TableName();

    [GeneratedRegex("^[a-z_]+$")]
    private static partial Regex ColumnName();

    /// <summary>The generated catalogue's person or employment column of a table (identifiers from the data design, checked before they are put in SQL).</summary>
    private static Located? Locate(string table)
    {
        var audit = HrmAuditCatalog.All.FirstOrDefault(t => t.Table == table);
        if (audit is null || !TableName().IsMatch(table))
        {
            return null;
        }

        if (audit.PersonColumn is { } p && ColumnName().IsMatch(p))
        {
            return new Located(table, p, true, audit);
        }

        return audit.EmploymentColumn is { } e && ColumnName().IsMatch(e) ? new Located(table, e, false, audit) : null;
    }

    private HashSet<string> ByteaColumns(string table)
    {
        var entity = db.Model.GetEntityTypes().FirstOrDefault(t => t.GetSchema() + "." + t.GetTableName() == table);
        return entity is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : entity.GetProperties().Where(p => p.ClrType == typeof(byte[])).Select(p => p.GetColumnName()).ToHashSet(StringComparer.Ordinal);
    }

    private Task<List<JsonObject>> RowsAsync(Located located, PersonalDataSubject subject, CancellationToken ct)
    {
        var sql = $"select (to_jsonb(t){ReadForms.GetValueOrDefault(located.Table, string.Empty)})::text from {located.Table} t where t.{located.Column} = any($1){OwnAnswersOnly.GetValueOrDefault(located.Table, string.Empty)} order by t.id limit {RowLimit + 1}";
        object[] args = OwnAnswersOnly.ContainsKey(located.Table) ? [Ids(located, subject), subject.EmploymentIds.ToArray()] : [Ids(located, subject)];
        return ReadAsync(sql, r => (JsonObject)JsonNode.Parse(r.GetString(0))!, ct, args);
    }

    private static Guid[] Ids(Located located, PersonalDataSubject subject) => located.IsPerson ? subject.PersonIds.ToArray() : subject.EmploymentIds.ToArray();

    private async Task<int> CountTablesAsync(IReadOnlyList<string> tables, PersonalDataSubject subject, CancellationToken ct)
    {
        var total = 0;
        foreach (var table in tables)
        {
            if (Locate(table) is { } located)
            {
                total += await CountAsync($"select count(*) from {located.Table} where {located.Column} = any($1)", ct, Ids(located, subject)).ConfigureAwait(false);
            }
        }

        return total;
    }

    private async Task<int> CountAsync(string sql, CancellationToken ct, params object[] args) =>
        (int)(await ReadAsync(sql, r => r.GetInt64(0), ct, args).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>Reads on the HR context's connection (inside its transaction when one is open); every value is a parameter.</summary>
    private async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params object[] args)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var command = new NpgsqlCommand(sql, connection, (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction());
            foreach (var arg in args)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = arg });
            }

            var list = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                list.Add(map(reader));
            }

            return list;
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
