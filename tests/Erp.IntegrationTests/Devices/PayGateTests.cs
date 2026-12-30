using System.Text.Json;
using Erp.IntegrationTests.Tenancy.Isolation;
using Erp.Kernel.Contracts.Documents;

namespace Erp.IntegrationTests.Devices;

/// <summary>
/// The phone gate of a person's own pay, judged by what the endpoints answer and not by their names (review S1.76b M4, R-2318; FR-HRM-MSEC-09, MOB-81): a generated endpoint of a table
/// with a salary-class field, or marked <c>holds_pay</c> (R-2683), asks the gate, and every other read or write the shipped employee role reaches either asks it or stands on the reviewed lists below with the reason why it shows no pay.
/// A browser passes the gate untouched (<c>DeviceTests</c>).
/// </summary>
public sealed partial class PayGateTests
{
    /// <summary>
    /// The hand-written reads the employee role reaches without the gate, by the reason why they show no pay of the person. <b>A new entry is a security decision</b>: read what the
    /// endpoint answers (not its name), and if any answer holds a salary, a deduction, a tax or a net, let it ask <c>RequireDeviceGate(DeviceGate.PayslipView)</c> instead.
    /// </summary>
    private static readonly Dictionary<string, string[]> ShowsNoPay = new(StringComparer.Ordinal)
    {
        ["Own account, sessions, phones and delegations; no figure of any kind."] =
        [
            "/api/aud/my-sign-ins", "/api/iam/me/delegations/", "/api/iam/me/devices",
            "/api/iam/me/mfa-devices", "/api/iam/me/sessions", "/api/iam/me/trusted-devices",
            "/api/ntf/push-tokens/", "/api/platform/me",
        ],
        ["A colleague to give feedback to: name and number only, by the staff directory's rule (R-3270)."] =
        [
            "/api/hrm/feedback/colleagues",
        ],
        ["The shell's texts, menu, settings and reference data; no person's record."] =
        [
            "/api/cfg/me/settings/{key}", "/api/cfg/saved-views/", "/api/cfg/saved-views/roles",
            "/api/kernel/capabilities", "/api/kernel/custom-fields/{entityType}", "/api/kernel/home", "/api/kernel/labels",
            "/api/kernel/me", "/api/kernel/menu", "/api/kernel/mobile/policy",
            "/api/kernel/texts", "/api/ref/currencies", "/api/ref/exchange-rate-gaps",
        ],
        ["What the person typed and has not sent; nothing the company worked out."] =
        [
            "/api/cfg/drafts/", "/api/cfg/drafts/{id:guid}",
        ],
        ["No pay table is offered to phones (no IMobileSyncSource of one exists); a receipt repeats the answer to the phone's own command."] =
        [
            "/api/sync/entities", "/api/sync/receipts", "/api/sync/uploads/{id:guid}",
            "/api/sync/{entity}",
        ],
        ["Requests and tasks: titles, states and the few fields a type declares in workflow.json. An amount of pay in a request is left out and named until the phone has passed the check (R-2684); the request itself stays open, so it can be decided. The totals of a pay run are left out for everybody when fewer than two people stand behind them (R-2690); the approver reads them on the run's page, which asks."] =
        [
            "/api/wf/inbox", "/api/wf/inbox/counts", "/api/wf/inbox/summary",
            "/api/wf/instances", "/api/wf/instances/{id:guid}", "/api/wf/my-requests",
            "/api/wf/tasks/{id:guid}",
        ],
        ["Project timesheets (S1.90): minutes, projects and notes; the tables hold no rate and no amount (R-2730), and pay never reads them."] =
        [
            "/api/hrm/my/timesheets/{day}", "/api/hrm/timesheets", "/api/hrm/timesheets/{id:guid}",
        ],
        ["Things and rooms: tag, condition, dates; the recovery value is null without hrm.assets.read_value, which only HR holds."] =
        [
            "/api/hrm/assets/consumables/{employmentId:guid}", "/api/hrm/assets/my", "/api/hrm/assets/my-bookings",
            "/api/hrm/assets/resources", "/api/hrm/assets/resources/{id:guid}/bookings",
        ],
        ["Days, hours, shifts, places and holidays; payroll works the money out elsewhere."] =
        [
            "/api/hrm/attendance/exceptions", "/api/hrm/attendance/location-notice", "/api/hrm/attendance/my-day", "/api/hrm/attendance/my-kiosk-pin",
            "/api/hrm/attendance/my-journey", "/api/hrm/attendance/my-location-exceptions", "/api/hrm/attendance/my-locations",
            "/api/hrm/attendance/punch-log", "/api/hrm/employments/{id:guid}/attendance-days", "/api/hrm/employments/{id:guid}/attendance-days/{date}/explain",
            "/api/hrm/employments/{id:guid}/attendance-penalties/left",
            "/api/hrm/employments/{id:guid}/holidays", "/api/hrm/holidays", "/api/hrm/me/attendance/days/{date}",
            "/api/hrm/me/attendance/month", "/api/hrm/shifts/effective", "/api/hrm/shifts/planned", "/api/hrm/attendance/duty-places", "/api/hrm/trails/my",
            "/api/hrm/trails/my/day",
        ],
        ["Leave in days and hours, never its value in money."] =
        [
            "/api/hrm/employments/{id:guid}/leave-balances", "/api/hrm/employments/{id:guid}/leave-transfer", "/api/hrm/leave-calendar",
            "/api/hrm/leave-requests/{id:guid}/coverage", "/api/hrm/leave-requests/{id:guid}/details", "/api/hrm/me/leave/requests",
            "/api/hrm/me/leave/summary", "/api/hrm/my/leave-balances",
        ],
        ["The person's own requests for a copy of their data: number, dates, state and two file ids. The files hold pay and ask the gate where they are opened (PrivacyCopyOwner, S1.89b)."] =
        [
            "/api/hrm/me/data-export",
        ],
        ["The person's record: names, contacts, job, documents by title. The bank accounts are masked here (the reveal asks its own gate), the payslip password is only \"set or not\"."] =
        [
            "/api/hrm/directory", "/api/hrm/document-types", "/api/hrm/documents",
            "/api/hrm/documents/{id:guid}", "/api/hrm/employee-list", "/api/hrm/employment-catalogue",
            "/api/hrm/employments/{id:guid}/as-of", "/api/hrm/me/bank-accounts", "/api/hrm/me/change-requests",
            "/api/hrm/me/change-rules", "/api/hrm/me/employments", "/api/hrm/me/functions",
            "/api/hrm/me/home", "/api/hrm/me/preboarding", "/api/hrm/me/profile",
            "/api/hrm/me/birthdays", "/api/hrm/me/date-display", "/api/hrm/me/profile/summary", "/api/hrm/me/search", "/api/hrm/me/service-kinds",
            "/api/hrm/me/service-requests", "/api/hrm/my/payslip-password",
        ],
        ["The list names a letter and says that it states the salary; the letter itself and its file ask the gate."] =
        [
            "/api/hrm/letter-types", "/api/hrm/letters",
        ],
        ["Dates, states and counts; open items carry a title and never an amount (S1.25b, S1.71c)."] =
        [
            "/api/hrm/employments/{id:guid}/checklists", "/api/hrm/employments/{id:guid}/clearance", "/api/hrm/me/exit",
            "/api/hrm/my/separation", "/api/hrm/onboarding/checklists", "/api/hrm/separation-catalogue",
            "/api/hrm/separations", "/api/hrm/separations/{id:guid}", "/api/hrm/checklist-tasks",
            "/api/hrm/my/buddy-of",
        ],
        ["Claim numbers and states, and what a new claim may choose from; the amounts of a claim ask the gate."] =
        [
            "/api/hrm/employments/{id:guid}/open-expense-claims", "/api/hrm/expense-claims/new-context",
            "/api/hrm/expense-claims/people", "/api/hrm/travel-requests/people", "/api/hrm/loans/people", // names and numbers of the rows on a page (G29)
        ],
        ["Announcements, polls, surveys, forms, policies, helpdesk and grievances: texts."] =
        [
            "/api/hrm/engagement/my/announcements", "/api/hrm/engagement/my/polls", "/api/hrm/engagement/my/surveys",
            "/api/hrm/form-responses/mine", "/api/hrm/form-responses/{id:guid}/detail", "/api/hrm/form-versions/{id:guid}/preview",
            "/api/hrm/helpdesk/categories", "/api/hrm/helpdesk/kb", "/api/hrm/helpdesk/kb/by-code/{code}",
            "/api/hrm/helpdesk/my-tickets", "/api/hrm/helpdesk/suggestions", "/api/hrm/helpdesk/tickets/{id:guid}",
            "/api/hrm/policy-publications/mine", "/api/hrm/case-types/raisable", "/api/hrm/my/cases", "/api/hrm/my/cases/hr-people",
        ],
        ["Courses, results and certificates; a cost shown here is the course's, not the person's."] =
        [
            "/api/hrm/learning/catalogue", "/api/hrm/learning/certifications", "/api/hrm/learning/my",
            "/api/hrm/learning/my/certifications", "/api/hrm/learning/my/requirements", "/api/hrm/learning/reports/budget-actual",
            "/api/hrm/learning/reports/compliance", "/api/hrm/learning/reports/expiring", "/api/hrm/learning/reports/hours-cost",
            "/api/hrm/learning/requirements", "/api/hrm/learning/sessions", "/api/hrm/learning/sessions/{id:guid}",
            "/api/hrm/learning/sessions/{id:guid}/enrolment-check", "/api/hrm/learning/team",
        ],
        ["Goals, reviews, feedback and plans: ratings and texts; a raise that follows is compensation, behind the gate."] =
        [
            "/api/hrm/my/check-ins", "/api/hrm/my/feedback", "/api/hrm/my/improvement-plans",
            "/api/hrm/performance/assignments/{id:guid}/form", "/api/hrm/performance/cycles/{id:guid}/goal-tree", "/api/hrm/performance/cycles/{id:guid}/participants",
            "/api/hrm/performance/cycles/{id:guid}/reviews", "/api/hrm/performance/goals", "/api/hrm/performance/goals/{id:guid}",
            "/api/hrm/performance/goals/{id:guid}/progress", "/api/hrm/performance/my", "/api/hrm/performance/my-reviews",
            "/api/hrm/performance/participants/{id:guid}/results", "/api/hrm/performance/participants/{id:guid}/reviews",
        ],
        ["Internal postings, own applications and an interviewer's scorecards: no pay range and no offer."] =
        [
            "/api/hrm/me/internal-applications", "/api/hrm/me/internal-jobs", "/api/hrm/me/internal-jobs/{id:guid}",
            "/api/hrm/recruitment/applications/{id:guid}/scorecards", "/api/hrm/recruitment/my/scorecards", "/api/hrm/recruitment/scorecards/{id:guid}",
        ],
        ["One's own notices and which of them come by e-mail (G1, R-3261): a title, a text and a link; no shipped text of an event names an amount, and pay is opened on its own page."] =
        [
            "/api/ntf/centre/items", "/api/ntf/centre/preferences", "/api/ntf/centre/unread-count",
        ],
        ["Field work: titles, places and states."] =
        [
            "/api/hrm/my/task-activity", "/api/hrm/my/tasks", "/api/hrm/task-blockers",
            "/api/hrm/tasks/{id:guid}/my-locations", "/api/hrm/tasks/{id:guid}/visibility",
        ],
    };

    /// <summary>The same for writes (review S1.76b N6): what they <b>answer</b>, a refusal with figures included, shows no pay of the person. The rule for a new entry is the one above.</summary>
    private static readonly Dictionary<string, string[]> AnswersNoPay = new(StringComparer.Ordinal)
    {
        ["Own account, sign-in, phones, delegations, saved views, drafts and settings; push tokens; the pieces of an upload."] =
        [
            "DELETE /api/cfg/drafts/{id:guid}", "DELETE /api/cfg/saved-views/{id:guid}", "DELETE /api/iam/me/sessions/{id:guid}",
            "DELETE /api/iam/me/trusted-devices/{id:guid}", "DELETE /api/ntf/push-tokens/{provider}", "POST /api/cfg/saved-views/",
            "POST /api/iam/auth/sign-out", "POST /api/iam/delegations/", "POST /api/iam/delegations/{id:guid}/revoke",
            "POST /api/iam/me/delegations/", "POST /api/iam/me/delegations/{id:guid}/revoke", "POST /api/iam/me/devices/{id:guid}/revoke",
            "POST /api/iam/me/mfa-devices", "POST /api/iam/me/mfa-devices/{id:guid}/confirm", "POST /api/iam/me/mfa-devices/{id:guid}/remove",
            "POST /api/iam/me/password", "POST /api/iam/me/recovery-codes", "POST /api/iam/step-up",
            "POST /api/platform/auth/sign-out", "POST /api/sync/uploads", "POST /api/sync/uploads/{id:guid}/abort",
            "POST /api/sync/uploads/{id:guid}/complete", "PUT /api/cfg/drafts/", "PUT /api/cfg/me/settings/{key}",
            "PUT /api/cfg/saved-views/{id:guid}", "PUT /api/ntf/push-tokens/", "PUT /api/sync/uploads/{id:guid}/chunks/{index:int}",
        ],
        ["One's own notices marked as read, and which of them come by e-mail (G1, R-3261)."] =
        [
            "POST /api/ntf/centre/items/read-all", "POST /api/ntf/centre/items/{id:guid}/read", "POST /api/ntf/centre/items/{id:guid}/unread", "PUT /api/ntf/centre/preferences",
        ],
        ["Decisions and answers in a request: the outcome and the state, never the request's figures."] =
        [
            "POST /api/wf/instances/{id:guid}/answer", "POST /api/wf/instances/{id:guid}/withdraw", "POST /api/wf/tasks/bulk-approve",
            "POST /api/wf/tasks/bulk-check", "POST /api/wf/tasks/{id:guid}/approve", "POST /api/wf/tasks/{id:guid}/ask",
            "POST /api/wf/tasks/{id:guid}/claim", "POST /api/wf/tasks/{id:guid}/reassign", "POST /api/wf/tasks/{id:guid}/reject",
            "POST /api/wf/tasks/{id:guid}/release", "POST /api/wf/tasks/{id:guid}/return",
        ],
        ["Punches, corrections, duty, overtime in minutes, waivers, notices, trails and optional holidays."] =
        [
            "POST /api/hrm/attendance/duty-requests", "POST /api/hrm/attendance/location-exceptions/{id:guid}/resubmit", "POST /api/hrm/attendance/location-notice/acknowledge", "POST /api/hrm/attendance/my-kiosk-pin",
            "POST /api/hrm/attendance/mobile-punches", "POST /api/hrm/attendance/overtime-entries/{id:guid}/allow", "POST /api/hrm/attendance/overtime-entries/{id:guid}/claim", "POST /api/hrm/attendance/overtime-requests",
            "POST /api/hrm/attendance/penalties/{id:guid}/waiver", "POST /api/hrm/attendance/punch", "POST /api/hrm/attendance/qr-punch",
            "POST /api/hrm/attendance/regularization-requests", "POST /api/hrm/trails/my/decision", "POST /api/hrm/trails/points",
            "PUT /api/hrm/employments/{id:guid}/optional-holidays",
        ],
        ["Project timesheets (S1.90): minutes, projects and notes; the tables hold no rate and no amount (R-2730), and pay never reads them."] =
        [
            "POST /api/hrm/my/timesheets/{day}/correction", "POST /api/hrm/my/timesheets/{day}/give-up", "PUT /api/hrm/my/timesheets/{day}",
        ],
        ["Leave: days and hours, the preview included; never their value."] =
        [
            "POST /api/hrm/leave-requests", "POST /api/hrm/leave-requests/preview", "POST /api/hrm/leave-requests/{id:guid}/cancel",
            "POST /api/hrm/leave-requests/{id:guid}/change", "POST /api/hrm/leave-requests/{id:guid}/submit", "PUT /api/hrm/leave-requests/{id:guid}/draft",
        ],
        ["Goals, reviews, check-ins, feedback, forms, courses and scorecards: ratings and texts."] =
        [
            "POST /api/hrm/check-ins", "POST /api/hrm/check-ins/{id:guid}/change", "POST /api/hrm/feedback",
            "POST /api/hrm/form-responses", "POST /api/hrm/form-responses/{id:guid}/submit", "POST /api/hrm/learning/enrolments",
            "POST /api/hrm/learning/enrolments/{id:guid}/feedback", "POST /api/hrm/learning/enrolments/{id:guid}/withdraw", "POST /api/hrm/performance/assignments/{id:guid}/cancel", "POST /api/hrm/performance/assignments/{id:guid}/decide",
            "POST /api/hrm/performance/assignments/{id:guid}/decline", "POST /api/hrm/performance/assignments/{id:guid}/submit", "POST /api/hrm/performance/cycles/{id:guid}/assignments/generate",
            "POST /api/hrm/performance/goals", "POST /api/hrm/performance/goals/{id:guid}/cancel", "POST /api/hrm/performance/goals/{id:guid}/cascade",
            "POST /api/hrm/performance/goals/{id:guid}/progress", "POST /api/hrm/performance/goals/{id:guid}/submit", "POST /api/hrm/performance/goals/{id:guid}/versions",
            "POST /api/hrm/performance/participants/{id:guid}/acknowledge", "POST /api/hrm/performance/participants/{id:guid}/assignments", "POST /api/hrm/performance/participants/{id:guid}/assignments/stop", "POST /api/hrm/recruitment/interviews/{id:guid}/respond",
            "POST /api/hrm/recruitment/scorecards/{id:guid}/submit", "PUT /api/hrm/form-responses/{id:guid}/answers", "PUT /api/hrm/performance/assignments/{id:guid}/answers",
            "PUT /api/hrm/performance/goals/{id:guid}", "PUT /api/hrm/recruitment/scorecards/{id:guid}",
        ],
        ["Field work, checklists, assets, documents, policies, announcements, polls, surveys, helpdesk, grievances, exits and internal jobs: states and texts."] =
        [
            "DELETE /api/hrm/documents/{id:guid}", "POST /api/hrm/assets/bookings/{id:guid}/cancel", "POST /api/hrm/assets/my/{id:guid}/acknowledge",
            "POST /api/hrm/assets/my/{id:guid}/return-request", "POST /api/hrm/assets/resources/{id:guid}/bookings", "POST /api/hrm/checklist-tasks/{id:guid}/claim",
            "POST /api/hrm/checklist-tasks/{id:guid}/done", "POST /api/hrm/checklist-tasks/{id:guid}/not-applicable", "POST /api/hrm/checklist-tasks/{id:guid}/start-form",
            "POST /api/hrm/documents", "POST /api/hrm/documents/{id:guid}/submit", "POST /api/hrm/engagement/my/announcements/{id:guid}/acknowledge",
            "POST /api/hrm/engagement/my/polls/{id:guid}/vote", "POST /api/hrm/engagement/my/surveys/{id:guid}/respond", "POST /api/hrm/helpdesk/kb/by-code/{code}/vote",
            "POST /api/hrm/helpdesk/tickets", "POST /api/hrm/helpdesk/tickets/{id:guid}/messages", "POST /api/hrm/helpdesk/tickets/{id:guid}/rating",
            "POST /api/hrm/me/bank-accounts/requests/{id:guid}/withdraw", "POST /api/hrm/me/change-requests", "PUT /api/hrm/me/change-requests/{id:guid}", "POST /api/hrm/me/data-export", "POST /api/hrm/me/internal-applications/{id:guid}/withdraw",
            "POST /api/hrm/me/internal-jobs/{id:guid}/apply", "POST /api/hrm/me/service-requests", "POST /api/hrm/me/service-requests/{id:guid}/cancel",
            "POST /api/hrm/my/cases", "POST /api/hrm/policy-publications/{id:guid}/acknowledge", "POST /api/hrm/separations",
            "POST /api/hrm/separations/{id:guid}/letters/{letterType}", "POST /api/hrm/tasks/{id:guid}/acknowledge", "POST /api/hrm/tasks/{id:guid}/cannot-perform",
            "POST /api/hrm/tasks/{id:guid}/checkpoints/{checkpointId:guid}/complete", "POST /api/hrm/tasks/{id:guid}/progress", "POST /api/hrm/tasks/{id:guid}/rework",
            "POST /api/hrm/tasks/{id:guid}/start", "POST /api/hrm/tasks/{id:guid}/submit",
        ],
        ["Read line by line (review S1.76b N6): the id, the number and the state of what was sent; the figures of a loan, a claim on a benefit, a tax declaration, a settlement or a letter are read through addresses that ask the gate."] =
        [
            "POST /api/hrm/comp/benefit-claims", "POST /api/hrm/letters/requests", "POST /api/hrm/letters/{id:guid}/acknowledge",
            "POST /api/hrm/loan-change-requests", "POST /api/hrm/me/settlement/{id:guid}/acknowledge", "POST /api/hrm/me/tax-declarations/{taxYear:int}/submit",
            "PUT /api/hrm/my/payslip-password",
        ],
        ["Read line by line: what the person has just typed about a bill or a trip comes back, with what is approved of it; costs of the person's work, not pay."] =
        [
            "POST /api/hrm/expense-claims", "POST /api/hrm/expense-claims/{id:guid}/cancel", "POST /api/hrm/expense-claims/{id:guid}/submit",
            "POST /api/hrm/travel-requests", "POST /api/hrm/travel-requests/{id:guid}/cancel", "POST /api/hrm/travel-requests/{id:guid}/submit",
            "PUT /api/hrm/expense-claims/{id:guid}", "PUT /api/hrm/travel-requests/{id:guid}/draft",
        ],
    };

    /// <summary>Writes that answer the document itself, the largest amount of a loan (a multiple of the salary) or a tax declaration with its verified amounts (R-2680).</summary>
    private static readonly string[] PayInAnAnswer = ["PUT /api/hrm/me/tax-declarations/{taxYear:int}", "POST /api/doc/templates/generate", "POST /api/hrm/loans", "POST /api/hrm/loans/preview"];

    private static readonly HashSet<string> NoPay = [.. ShowsNoPay.Values.SelectMany(p => p).Select(p => "GET " + p)];

    /// <summary>The files a phone opens without the gate, by their owner: papers people hand in, evidence and company files. An owner whose files state a person's pay asks it.</summary>
    private static readonly HashSet<string> FilesWithoutGate = new(StringComparer.Ordinal)
    {
        // Papers a person hands in or is given that are not a statement of pay: bills, medical notes, proofs of a deduction, certificates of a course, the photo and the card.
        "BenefitClaimAttachmentOwner", "ExpenseClaimAttachmentOwner", "TaxDeclarationFileOwner", "LeaveRequestAttachmentOwner", "EmployeeDocumentAttachmentOwner", "LearningFileOwner",
        "PersonPhotoAttachmentOwner", "IdCardAttachmentOwner",
        // G14: proofs of a change of personal data, which only the employee's side adds. Papers on an HR request or a ticket ask the gate once somebody else added one (R-3755).
        "ChangeRequestFileOwner",
        // Evidence of work, time and performance.
        "RegularizationAttachmentOwner", "DutyRequestAttachmentOwner", "LocationExceptionAttachmentOwner", "TaskFileOwner", "ChecklistItemFileOwner", "PerformanceFileOwner",
        // Cases and candidates: their own rules, and no pay.
        "CaseFileOwner", "CaseNoteFileOwner", "CaseExportFileOwner", "ApplicationFileOwner", "AssessmentFileOwner", "ReferenceCheckFileOwner",
        // The company's files: filings, policies, the base of a company fund, branding, papers of a company or an approval.
        "ComplianceFileOwner", "PublicationAttachmentOwner", "CompanyFundFileOwner", "CompanyAttachmentOwner", "BrandingAttachmentOwner", "WorkflowTaskOwner",
    };

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_S176b_every_generated_endpoint_of_a_salary_class_table_asks_the_gate()
    {
        var salary = SalaryTables();
        Assert.True(salary.Count >= 30, $"only {salary.Count} tables with a salary-class field were found");
        Assert.Contains("hrm.pay_results", salary);
        Assert.Superset(new HashSet<string> { "hrm.pay_runs", "itg.accounting_events", "itg.journal_exports", "hrm.company_contributions" }, salary); // R-2683, R-2691: a total may be about one person
        var generated = EndpointInventory.All.Where(e => e.Generated && e.Resource is not null && salary.Contains(e.Resource)).ToList();
        Assert.True(generated.Count >= 40, $"only {generated.Count} generated endpoints of such tables were found");
        Assert.Empty(generated.Where(e => e.DeviceGate is null).Select(e => e.Key));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_S176b_every_read_the_employee_role_reaches_asks_the_gate_or_was_judged_to_show_no_pay()
    {
        var role = EmployeePermissions();
        var salary = SalaryTables();
        var reads = EndpointInventory.All.Where(e => e.Method == "GET" && !e.Anonymous && (string.IsNullOrEmpty(e.Permission) || role.Any(p => Matches(p, e.Permission)))).ToList();
        Assert.True(reads.Count > 150, $"only {reads.Count} reads were found");
        // A generated read answers its table's own columns, so the design's classes decide it (the test above); the rest was read by a person.
        var open = reads.Where(e => e.DeviceGate is null && !(e.Generated && !salary.Contains(e.Resource!))).Select(e => e.Key).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(open.TrueForAll(NoPay.Contains), "These reads neither ask the phone gate nor were judged: ask it (RequireDeviceGate) or say on the list why they show no pay."
            + Environment.NewLine + string.Join(Environment.NewLine, open.Where(k => !NoPay.Contains(k))));
        Assert.Empty(NoPay.Except(open, StringComparer.Ordinal)); // nothing on the list that is gone or asks the gate by now
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_S176b_every_write_the_employee_role_reaches_asks_the_gate_or_was_judged_to_answer_no_pay()
    {
        var role = EmployeePermissions();
        var writes = EndpointInventory.All.Where(e => e.Method != "GET" && !e.Anonymous && (string.IsNullOrEmpty(e.Permission) || role.Any(p => Matches(p, e.Permission)))).ToList();
        Assert.True(writes.Count > 100, $"only {writes.Count} writes were found");
        Assert.All(PayInAnAnswer, k => Assert.NotNull(writes.Single(e => e.Key == k).DeviceGate));
        var judged = AnswersNoPay.Values.SelectMany(p => p).ToList();
        var open = writes.Where(e => e.DeviceGate is null).Select(e => e.Key).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(open.TrueForAll(judged.Contains), "These writes neither ask the phone gate nor were judged: ask it (RequireDeviceGate) or say on the list why their answer, a refusal included, shows no pay."
            + Environment.NewLine + string.Join(Environment.NewLine, open.Where(k => !judged.Contains(k))));
        Assert.Empty(judged.Except(open, StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_S176b_every_owner_of_files_asks_the_gate_or_was_judged_to_hold_no_statement_of_pay()
    {
        var owners = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name is "Erp.Hrm.Infrastructure" or "Erp.Kernel.Infrastructure").SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAttachmentOwner).IsAssignableFrom(t)).ToList();
        Assert.True(owners.Count >= 25, $"only {owners.Count} owners of files were found");
        var open = owners.Where(t => !typeof(IDeviceGatedAttachmentOwner).IsAssignableFrom(t)).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Empty(open.Except(FilesWithoutGate, StringComparer.Ordinal));
        Assert.Empty(FilesWithoutGate.Except(open, StringComparer.Ordinal));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_R2680_every_hand_written_HR_address_asks_the_gate_or_was_judged_to_show_nobodys_pay()
    {
        var hand = EndpointInventory.All.Where(e => !e.Generated && !e.Anonymous && e.Pattern.StartsWith("/api/hrm/", StringComparison.Ordinal)).ToList();
        Assert.True(hand.Count > 900, $"only {hand.Count} hand-written HR addresses were found");
        var others = OtherRolesSeeNoPay.Values.SelectMany(p => p).ToList();
        Assert.Equal(others.Count, others.Distinct(StringComparer.Ordinal).Count());
        var judged = others.Concat(NoPay).Concat(AnswersNoPay.Values.SelectMany(p => p)).ToHashSet(StringComparer.Ordinal);
        var open = hand.Where(e => e.DeviceGate is null).Select(e => e.Key).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(open.TrueForAll(judged.Contains), "These addresses neither ask the phone gate nor were judged: ask it (RequireDeviceGate) or say on the list why their answer, a refusal included, shows nobody's pay."
            + Environment.NewLine + string.Join(Environment.NewLine, open.Where(k => !judged.Contains(k))));
        Assert.Empty(others.Except(open, StringComparer.Ordinal)); // nothing on the list that is gone or asks the gate by now
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_R2692_every_hand_written_address_of_the_kernel_asks_the_gate_or_was_judged_to_show_nobodys_pay()
    {
        var hand = EndpointInventory.All.Where(e => !e.Generated && !e.Anonymous && !e.Pattern.StartsWith("/api/hrm/", StringComparison.Ordinal) && !e.Pattern.StartsWith("/api/platform/", StringComparison.Ordinal)).ToList();
        Assert.True(hand.Count > 380, $"only {hand.Count} hand-written addresses of the kernel were found");
        var judgedHere = KernelShowsNoPay.Values.SelectMany(p => p).ToList();
        Assert.Equal(judgedHere.Count, judgedHere.Distinct(StringComparer.Ordinal).Count());
        var judged = judgedHere.Concat(NoPay).Concat(AnswersNoPay.Values.SelectMany(p => p)).ToHashSet(StringComparer.Ordinal);
        var open = hand.Where(e => e.DeviceGate is null).Select(e => e.Key).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.True(open.TrueForAll(judged.Contains), "These addresses neither ask the phone gate nor were judged: ask it (RequirePayGate) or say on the list why their answer, a refusal included, shows nobody's pay."
            + Environment.NewLine + string.Join(Environment.NewLine, open.Where(k => !judged.Contains(k))));
        Assert.Empty(judgedHere.Except(open, StringComparer.Ordinal)); // nothing on the list that is gone or asks the gate by now
    }

    /// <summary>The ways out of the kernel that may carry pay as a file or as before and after values (R-2626). The service asks only when the list, the import type or the table holds such data (<c>DeviceTests</c>).</summary>
    private static readonly string[] WaysOut =
    [
        "GET /api/aud/changes", "GET /api/aud/export", "GET /api/aud/history/{entityType}/{id:guid}", "GET /api/itg/exports/{id:guid}/download", "GET /api/itg/file-exchanges/{id:guid}/runs/{runId:guid}/file",
        "GET /api/iam/maker-checker-requests/pending", "GET /api/itg/imports/batches/{id:guid}/errors.csv", "GET /api/itg/portable-exports/{id:guid}/parts/{part:int}", "POST /api/itg/exports/",
    ];

    /// <summary>Files of the same kernel areas that hold no record of a person.</summary>
    private static readonly string[] EmptyForms = ["GET /api/itg/imports/templates/{id:guid}/file"];

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public void FR_HRM_MSEC_09_MOB_81_R2626_every_way_out_as_a_file_asks_the_gate()
    {
        foreach (var key in WaysOut)
        {
            Assert.True(EndpointInventory.All.SingleOrDefault(e => e.Key == key)?.DeviceGate == Erp.Kernel.Contracts.Identity.MobileCodes.PayFunction, key + " is not there or does not ask the phone gate");
        }

        // A new address of these areas that hands out a file is asked too, or stands on the list of empty forms.
        string[] ends = ["/file", "/download", ".csv", ".xlsx", ".zip", "/parts/{part:int}", "/export", "/content"];
        var files = EndpointInventory.All.Where(e => (e.Pattern.StartsWith("/api/itg/", StringComparison.Ordinal) || e.Pattern.StartsWith("/api/aud/", StringComparison.Ordinal)) && ends.Any(x => e.Pattern.EndsWith(x, StringComparison.Ordinal))).ToList();
        Assert.True(files.Count >= 6, $"only {files.Count} such addresses were found");
        Assert.Equal(EmptyForms, files.Where(e => e.DeviceGate is null).Select(e => e.Key).Order(StringComparer.Ordinal));
    }

    private static bool Matches(string pattern, string permission)
    {
        var star = pattern.IndexOf('*', StringComparison.Ordinal);
        return star < 0 ? pattern == permission : permission.StartsWith(pattern[..star], StringComparison.Ordinal) && permission.EndsWith(pattern[(star + 1)..], StringComparison.Ordinal);
    }

    /// <summary>The tables whose answers are about pay: those with a salary-class field, and those the design marks (<c>holds_pay</c>, R-2683), read from the generated catalogues.</summary>
    private static HashSet<string> SalaryTables() =>
        [.. Hrm.Infrastructure.Generated.HrmResourceCatalog.All.Concat(Kernel.Infrastructure.Generated.KernelResourceCatalog.All).Where(r => r.HoldsPay).Select(r => r.Resource)];

    private static List<string> EmployeePermissions()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(d!.FullName, "Erp.sln")))
        {
            d = d.Parent;
        }

        using var roles = JsonDocument.Parse(File.ReadAllText(Path.Combine(d.FullName, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json")));
        var list = roles.RootElement.ValueKind == JsonValueKind.Array ? roles.RootElement : roles.RootElement.GetProperty("roles");
        return [.. list.EnumerateArray().Single(r => r.GetProperty("code").GetString() == "employee").GetProperty("permissions").EnumerateArray().Select(p => p.GetString()!)];
    }
}
