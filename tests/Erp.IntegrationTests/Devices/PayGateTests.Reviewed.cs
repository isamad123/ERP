namespace Erp.IntegrationTests.Devices;

public sealed partial class PayGateTests
{
    /// <summary>
    /// The other hand-written HR addresses that ask no phone gate, whatever role reaches them (R-2680), by the reason why their answer, a refusal included, shows nobody's pay. Judged in S1.74d by reading the
    /// code and by the fields the test suites really received. <b>A new entry is a security decision</b>: read what the address answers (not its name); if it can hold a salary, a deduction, a tax, a net or an
    /// offer, or a total behind which a single person may stand (a run, a journal event or a fund of one, R-2690, R-2691), let it ask <c>RequireDeviceGate(DeviceGate.PayslipView)</c> instead.
    /// </summary>
    private static readonly Dictionary<string, string[]> OtherRolesSeeNoPay = new(StringComparer.Ordinal)
    {
        ["Figures of a group of people, never of one: a group below the company's smallest number is left out, and a single person is a link to a page with its own rules (WSP-28, WSP-33)."] =
        [
            "GET /api/hrm/executive/dashboard", "GET /api/hrm/executive/definitions", "GET /api/hrm/executive/indicators/{code}", "GET /api/hrm/executive/map",
        ],
        ["Names a form chooses from (gap part G2): pay parts and policies by code and name, and the company's own bank accounts by bank, title and currency; no amount and no person."] =
        [
            "GET /api/hrm/loan-types/choices", "GET /api/hrm/expense-categories/choices", "GET /api/hrm/pay-groups/bank-accounts",
        ],
        ["Rules and rates of the company or the law, about nobody: tax tables, exchange rates, pay bands of grades, pay components and formulas, kinds of loans and benefits."] =
        [
            "GET /api/hrm/comp/bands", "POST /api/hrm/comp/bands", "GET /api/hrm/comp/benefit-plans", "POST /api/hrm/comp/benefit-plans", "PUT /api/hrm/comp/benefit-plans/{id:guid}",
            "POST /api/hrm/loan-types", "PUT /api/hrm/loan-types/{id:guid}", "POST /api/hrm/pay-components", "PUT /api/hrm/pay-components/{id:guid}",
            "GET /api/hrm/pay-components/{id:guid}/detail", "POST /api/hrm/pay-components/{id:guid}/versions", "POST /api/hrm/pay-formulas/check", "GET /api/hrm/pay-input-names",
            "GET /api/hrm/pay-periods/{id:guid}/rates", "POST /api/hrm/pay-periods/{id:guid}/rates", "GET /api/hrm/pay-periods/{id:guid}/reference-rates", "GET /api/hrm/pay/tax/rules", "GET /api/hrm/pay/tax/tables",
            "POST /api/hrm/pay/tax/tables", "POST /api/hrm/pay/tax/tables/{id:guid}/correct",
        ],
        ["Decisions where a rule was overridden (G7, R-3766): when, which run, whose employee number, who decided and the reason typed; the reader never takes an amount from the record."] =
        [
            "GET /api/hrm/pay/exceptions",
        ],
        ["What the company spends on hiring, by post and month; nobody's pay."] =
        [
            "GET /api/hrm/recruitment/reports/{code}", "GET /api/hrm/recruitment/requisitions/{id:guid}/costs", "POST /api/hrm/recruitment/requisitions/{id:guid}/costs",
            "POST /api/hrm/recruitment/requisitions/{id:guid}/costs/{costId:guid}/remove",
        ],
        ["Courses, results and training rules; writing a training bond or its waiver answers its id and state, the amounts of a bond ask the gate."] =
        [
            "POST /api/hrm/learning/bonds", "POST /api/hrm/learning/bonds/{id:guid}/waiver-request", "POST /api/hrm/learning/records", "POST /api/hrm/learning/records/{id:guid}/correct",
            "POST /api/hrm/learning/requirements/{id:guid}/waive", "POST /api/hrm/learning/sessions", "PUT /api/hrm/learning/sessions/{id:guid}",
            "POST /api/hrm/learning/sessions/{id:guid}/cancel", "POST /api/hrm/learning/sessions/{id:guid}/open", "POST /api/hrm/learning/sessions/{id:guid}/results",
            "GET /api/hrm/learning/training-rules", "POST /api/hrm/learning/training-rules", "PUT /api/hrm/learning/training-rules/{id:guid}",
            "POST /api/hrm/learning/training-rules/{id:guid}/apply", "POST /api/hrm/learning/training-rules/{id:guid}/deactivate",
        ],
        ["Read line by line in S1.74d: the steps of payroll answer an id, a number, a state, flags or counts. The amounts are read through addresses that ask the gate."] =
        [
            "POST /api/hrm/journals/events/{id:guid}/reverse", "POST /api/hrm/liabilities/accrue", "POST /api/hrm/loans/{id:guid}/cancel",
            "POST /api/hrm/loans/{id:guid}/disburse", "POST /api/hrm/loans/{id:guid}/installments/{installmentId:guid}/adjust", "POST /api/hrm/loans/{id:guid}/receipts", "POST /api/hrm/travel-requests/{id:guid}/advance-write-off",
            "GET /api/hrm/parallel-mappings", "POST /api/hrm/parallel-mappings", "POST /api/hrm/parallel-mappings/import", "POST /api/hrm/parallel-mappings/{id:guid}/end",
            "POST /api/hrm/parallel-runs/{id:guid}/accept", "POST /api/hrm/parallel-runs/{id:guid}/assign", "POST /api/hrm/parallel-runs/{id:guid}/import",
            "POST /api/hrm/parallel-runs/{id:guid}/signoff-request", "GET /api/hrm/pay-calendar", "POST /api/hrm/pay-groups/{id:guid}/periods/generate", "POST /api/hrm/pay-groups/{id:guid}/periods/remove", "POST /api/hrm/pay-inputs",
            "GET /api/hrm/pay-inputs/waiting", "POST /api/hrm/pay-inputs/waiting/{requestId:guid}/take-back", "POST /api/hrm/pay-inputs/{id:guid}/cancel", "PUT /api/hrm/pay-periods/{id:guid}", "GET /api/hrm/pay-periods/{id:guid}/readiness", "GET /api/hrm/pay-result-reversal-views",
            "POST /api/hrm/pay-results/{id:guid}/reverse", "POST /api/hrm/pay-runs", "POST /api/hrm/pay-runs/{id:guid}/calculate", "POST /api/hrm/pay-runs/{id:guid}/cancel",
            "POST /api/hrm/pay-runs/{id:guid}/cancel-calculation", "POST /api/hrm/pay-runs/{id:guid}/close", "GET /api/hrm/pay-runs/{id:guid}/flags",
            "POST /api/hrm/pay-runs/{id:guid}/flags/resolve", "POST /api/hrm/pay-runs/{id:guid}/holds", "POST /api/hrm/pay-runs/{id:guid}/lock", "POST /api/hrm/pay-runs/{id:guid}/payslips",
            "POST /api/hrm/pay-runs/{id:guid}/recalculate", "POST /api/hrm/pay-runs/{id:guid}/reopen", "POST /api/hrm/pay-runs/{id:guid}/review", "POST /api/hrm/pay-runs/{id:guid}/validate",
            "GET /api/hrm/pay/contributions/missing", "POST /api/hrm/pay/tax/classes/evaluate", "POST /api/hrm/payment-batches/{id:guid}/download",
            "POST /api/hrm/payment-batches/{id:guid}/confirm", "POST /api/hrm/payment-batches/{id:guid}/status-import", "POST /api/hrm/payment-batches/{id:guid}/validate", "POST /api/hrm/payment-lines/{id:guid}/mark",
            "GET /api/hrm/payroll-reports", "POST /api/hrm/payslips/{id:guid}/resend", "POST /api/hrm/pf/accounts", "POST /api/hrm/pf/accounts/{id:guid}/close",
            "POST /api/hrm/pf/accounts/{id:guid}/entries", "POST /api/hrm/retro-adjustments/{id:guid}/cancel", "POST /api/hrm/retro-adjustments/{id:guid}/defer",
            "POST /api/hrm/salary-holds/{id:guid}/release", "POST /api/hrm/settlements", "POST /api/hrm/settlements/{id:guid}/assets", "POST /api/hrm/settlements/{id:guid}/cancel",
            "POST /api/hrm/settlements/{id:guid}/documents", "POST /api/hrm/settlements/{id:guid}/items/{itemId:guid}/resolve",
            "POST /api/hrm/settlements/{id:guid}/lines/{lineId:guid}/remove", "POST /api/hrm/settlements/{id:guid}/submit", "POST /api/hrm/tax-certificates/generate",
        ],
        ["Read line by line in S1.74d: a claim, an enrolment, a pay change, a tax paper or a raise answers its id and state; a refusal names the field and never an amount."] =
        [
            "POST /api/hrm/comp/benefit-claims/{id:guid}/decide", "POST /api/hrm/comp/benefit-claims/{id:guid}/paid", "POST /api/hrm/comp/benefit-claims/{id:guid}/payment", "POST /api/hrm/comp/benefit-enrollments",
            "POST /api/hrm/comp/benefit-enrollments/{id:guid}/change", "POST /api/hrm/comp/benefit-enrollments/{id:guid}/end", "POST /api/hrm/comp/increment-cycles",
            "PUT /api/hrm/comp/increment-cycles/{id:guid}", "POST /api/hrm/comp/increment-cycles/{id:guid}/apply", "POST /api/hrm/comp/increment-cycles/{id:guid}/exception",
            "POST /api/hrm/comp/increment-cycles/{id:guid}/generate", "POST /api/hrm/comp/increment-cycles/{id:guid}/move", "POST /api/hrm/employments/{id:guid}/compensation",
            "POST /api/hrm/employments/{id:guid}/previous-employer-income",
        ],
        ["Bills, card files and trips: what the person or the finance desk has just sent in, with its id and state; costs of the work, not pay."] =
        [
            "POST /api/hrm/card-statement-lines/{id:guid}/ignore", "POST /api/hrm/card-statement-lines/{id:guid}/match", "POST /api/hrm/card-statement-lines/{id:guid}/unmatch",
            "POST /api/hrm/card-statements", "POST /api/hrm/card-statements/read-file", "POST /api/hrm/card-statements/{id:guid}/rematch",
        ],
        ["Offers as a list, and the hiring step: names, dates and states, and the names of the pay items an offer may use. The amounts of an offer ask the gate."] =
        [
            "GET /api/hrm/recruitment/offers", "POST /api/hrm/recruitment/offers/{id:guid}/compensation", "GET /api/hrm/recruitment/offers/{id:guid}/hire",
            "POST /api/hrm/recruitment/offers/{id:guid}/hire", "GET /api/hrm/recruitment/applications/{id:guid}/pay-items",
        ],
        ["Posts and headcount in full-time equivalents and heads; the money of a plan asks the gate."] =
        [
            "POST /api/hrm/jobs", "GET /api/hrm/jobs/{id:guid}/description", "GET /api/hrm/jobs/{id:guid}/positions", "POST /api/hrm/jobs/{id:guid}/status",
            "POST /api/hrm/jobs/{id:guid}/versions", "GET /api/hrm/org-chart", "POST /api/hrm/org-chart/export", "GET /api/hrm/org-model", "POST /api/hrm/planning/headcount-plans",
            "POST /api/hrm/planning/headcount-plans/{id:guid}/approve", "POST /api/hrm/planning/headcount-plans/{id:guid}/cancel", "PUT /api/hrm/planning/headcount-plans/{id:guid}/lines",
            "GET /api/hrm/planning/succession", "POST /api/hrm/planning/succession/successors", "POST /api/hrm/planning/succession/successors/{id:guid}/withdraw", "POST /api/hrm/positions",
            "POST /api/hrm/positions/{id:guid}/changes", "POST /api/hrm/positions/{id:guid}/close", "GET /api/hrm/positions/{id:guid}/holders", "POST /api/hrm/restructures",
            "POST /api/hrm/restructures/{id:guid}/cancel", "GET /api/hrm/restructures/{id:guid}/impact", "POST /api/hrm/restructures/{id:guid}/publish",
            "PUT /api/hrm/restructures/{id:guid}/steps", "POST /api/hrm/restructures/{id:guid}/submit", "POST /api/hrm/strength-exceptions", "GET /api/hrm/strength-report",
            "GET /api/hrm/strength-report/drill", "GET /api/hrm/strength-report/export",
        ],
        ["Hiring: postings, candidates, applications, interviews, tests, scorecards and pools; no pay range and no offer."] =
        [
            "GET /api/hrm/recruitment/applications", "GET /api/hrm/recruitment/applications/{id:guid}", "GET /api/hrm/recruitment/applications/{id:guid}/assessments",
            "POST /api/hrm/recruitment/applications/{id:guid}/assessments", "GET /api/hrm/recruitment/applications/{id:guid}/history",
            "POST /api/hrm/recruitment/applications/{id:guid}/interviews", "POST /api/hrm/recruitment/applications/{id:guid}/move", "POST /api/hrm/recruitment/applications/{id:guid}/parse",
            "POST /api/hrm/recruitment/applications/{id:guid}/parse/confirm", "GET /api/hrm/recruitment/applications/{id:guid}/reference-checks",
            "POST /api/hrm/recruitment/applications/{id:guid}/reference-checks", "POST /api/hrm/recruitment/applications/{id:guid}/reference-consents",
            "POST /api/hrm/recruitment/applications/{id:guid}/reject", "POST /api/hrm/recruitment/applications/{id:guid}/reopen", "POST /api/hrm/recruitment/applications/{id:guid}/review",
            "POST /api/hrm/recruitment/applications/{id:guid}/withdraw", "POST /api/hrm/recruitment/assessments/push", "POST /api/hrm/recruitment/candidate-merges",
            "GET /api/hrm/recruitment/candidate-merges/preview", "GET /api/hrm/recruitment/candidates", "GET /api/hrm/recruitment/candidates/{id:guid}",
            "GET /api/hrm/recruitment/candidates/{id:guid}/duplicates", "POST /api/hrm/recruitment/candidates/{id:guid}/erase", "GET /api/hrm/recruitment/interviews",
            "GET /api/hrm/recruitment/interviews/availability", "GET /api/hrm/recruitment/interviews/{id:guid}", "GET /api/hrm/recruitment/interviews/{id:guid}/calendar",
            "POST /api/hrm/recruitment/interviews/{id:guid}/cancel", "POST /api/hrm/recruitment/interviews/{id:guid}/complete", "POST /api/hrm/recruitment/interviews/{id:guid}/reschedule",
            "GET /api/hrm/recruitment/pipelines", "POST /api/hrm/recruitment/pipelines", "GET /api/hrm/recruitment/pipelines/{id:guid}", "PUT /api/hrm/recruitment/pipelines/{id:guid}",
            "POST /api/hrm/recruitment/pipelines/{id:guid}/archive", "GET /api/hrm/recruitment/postings", "POST /api/hrm/recruitment/postings", "GET /api/hrm/recruitment/postings/{id:guid}",
            "PUT /api/hrm/recruitment/postings/{id:guid}", "GET /api/hrm/recruitment/postings/{id:guid}/board", "POST /api/hrm/recruitment/postings/{id:guid}/close",
            "GET /api/hrm/recruitment/postings/{id:guid}/compare", "POST /api/hrm/recruitment/postings/{id:guid}/publish", "PUT /api/hrm/recruitment/postings/{id:guid}/questions",
            "POST /api/hrm/recruitment/postings/{id:guid}/unpublish", "PUT /api/hrm/recruitment/reference-checks/{id:guid}", "GET /api/hrm/recruitment/people", "GET /api/hrm/recruitment/requisitions",
            "POST /api/hrm/recruitment/requisitions", "GET /api/hrm/recruitment/requisitions/{id:guid}", "PUT /api/hrm/recruitment/requisitions/{id:guid}",
            "POST /api/hrm/recruitment/requisitions/{id:guid}/cancel", "GET /api/hrm/recruitment/requisitions/{id:guid}/check", "POST /api/hrm/recruitment/requisitions/{id:guid}/close",
            "POST /api/hrm/recruitment/requisitions/{id:guid}/submit", "GET /api/hrm/recruitment/scorecard-templates", "POST /api/hrm/recruitment/scorecard-templates",
            "PUT /api/hrm/recruitment/scorecard-templates/{id:guid}", "GET /api/hrm/recruitment/talent-pools", "POST /api/hrm/recruitment/talent-pools",
            "GET /api/hrm/recruitment/talent-pools/{id:guid}/members", "POST /api/hrm/recruitment/talent-pools/{id:guid}/members",
            "POST /api/hrm/recruitment/talent-pools/{id:guid}/members/{candidateId:guid}/remove", "GET /api/hrm/recruitment/talent-search",
            "GET /api/hrm/recruitment/choices", "GET /api/hrm/recruitment/templates", "POST /api/hrm/recruitment/templates", "PUT /api/hrm/recruitment/templates/{id:guid}",
        ],
        ["Rules the company sets for time, leave, probation and the like, and what applies to whom; an amount in a rule is about nobody."] =
        [
            "POST /api/hrm/policies", "POST /api/hrm/policies/pack-impact", "POST /api/hrm/policies/simulate", "GET /api/hrm/policies/{id:guid}/detail",
            "PUT /api/hrm/policies/{id:guid}/name", "POST /api/hrm/policies/{id:guid}/retire", "GET /api/hrm/policies/{id:guid}/uses", "POST /api/hrm/policies/{id:guid}/versions",
            "GET /api/hrm/policy-assignment-sets", "POST /api/hrm/policy-assignment-sets/activate", "POST /api/hrm/policy-assignment-sets/check", "GET /api/hrm/policy-resolution",
            "GET /api/hrm/policy-types", "POST /api/hrm/policy-versions/{id:guid}/activate", "GET /api/hrm/policy-versions/{id:guid}/changes",
            "DELETE /api/hrm/policy-versions/{id:guid}/draft", "PUT /api/hrm/policy-versions/{id:guid}/parameters",
        ],
        ["Attendance, sites, devices, rosters, shifts, holidays and overtime: places, days, minutes and states."] =
        [
            "GET /api/hrm/attendance/adjustments", "POST /api/hrm/attendance/adjustments", "POST /api/hrm/attendance/adjustments/impact", "GET /api/hrm/attendance/adjustments/{id:guid}",
            "GET /api/hrm/attendance/dashboard", "GET /api/hrm/attendance/dashboard/location-people", "GET /api/hrm/attendance/dashboard/people", "GET /api/hrm/attendance/device-maps",
            "POST /api/hrm/attendance/device-maps", "POST /api/hrm/attendance/device-maps/{id:guid}/end", "POST /api/hrm/attendance/device-maps/{id:guid}/removal-done",
            "GET /api/hrm/attendance/devices", "POST /api/hrm/attendance/devices", "PUT /api/hrm/attendance/devices/{id:guid}", "POST /api/hrm/attendance/devices/{id:guid}/push",
            "POST /api/hrm/attendance/devices/{id:guid}/sync", "POST /api/hrm/attendance/events", "POST /api/hrm/attendance/fences/check", "POST /api/hrm/attendance/fences/read-file",
            "POST /api/hrm/attendance/fences/{id:guid}/withdraw", "POST /api/hrm/attendance/kiosk/punch", "GET /api/hrm/attendance/kiosk", "POST /api/hrm/attendance/kiosk/pin",
            "GET /api/hrm/attendance/my-kiosk-pin", "POST /api/hrm/attendance/my-kiosk-pin", "GET /api/hrm/attendance/kiosk-pins", "POST /api/hrm/attendance/kiosk-pins/start-codes", "GET /api/hrm/attendance/location-evidence/{eventId:guid}",
            "POST /api/hrm/attendance/location-exceptions/{id:guid}/decide", "GET /api/hrm/attendance/location-indicators", "GET /api/hrm/attendance/location-map",
            "GET /api/hrm/attendance/location-map/summary", "GET /api/hrm/attendance/location-notices", "POST /api/hrm/attendance/location-notices",
            "POST /api/hrm/attendance/location-notices/publish", "POST /api/hrm/attendance/location-policy/simulate", "GET /api/hrm/attendance/location-purposes/dpia",
            "GET /api/hrm/attendance/location-purposes/register", "POST /api/hrm/attendance/location-purposes/suggested", "PUT /api/hrm/attendance/location-purposes/{id:guid}",
            "GET /api/hrm/attendance/location-use", "POST /api/hrm/attendance/location-use/acknowledge", "GET /api/hrm/attendance/periods", "GET /api/hrm/attendance/periods/{id:guid}",
            "GET /api/hrm/attendance/periods/{id:guid}/late-events", "POST /api/hrm/attendance/periods/{id:guid}/lock-request", "POST /api/hrm/attendance/periods/{id:guid}/reopen-request",
            "GET /api/hrm/attendance/qr-code", "GET /api/hrm/attendance/qr-locations", "GET /api/hrm/attendance/reports", "GET /api/hrm/attendance/reports/{code}", "POST /api/hrm/attendance/site-applicability/preview",
            "POST /api/hrm/attendance/site-applicability/{id:guid}/end", "POST /api/hrm/attendance/site-applicability/{id:guid}/remove", "GET /api/hrm/attendance/sites",
            "POST /api/hrm/attendance/sites", "GET /api/hrm/attendance/sites/address-search", "GET /api/hrm/attendance/sites/{id:guid}", "PUT /api/hrm/attendance/sites/{id:guid}",
            "POST /api/hrm/attendance/sites/{id:guid}/activate", "POST /api/hrm/attendance/sites/{id:guid}/applicability", "POST /api/hrm/attendance/sites/{id:guid}/archive",
            "POST /api/hrm/attendance/sites/{id:guid}/deactivate", "GET /api/hrm/attendance/sites/{id:guid}/employees", "POST /api/hrm/attendance/sites/{id:guid}/fences",
            "GET /api/hrm/attendance/unmapped", "POST /api/hrm/attendance/unmapped/{id:guid}/discard", "GET /api/hrm/employments/{id:guid}/weekly-off", "GET /api/hrm/field-duty-assignments",
            "POST /api/hrm/field-duty-assignments", "POST /api/hrm/field-duty-assignments/{id:guid}/cancel", "POST /api/hrm/rosters", "PUT /api/hrm/rosters/{id:guid}",
            "POST /api/hrm/rosters/{id:guid}/assign", "GET /api/hrm/rosters/{id:guid}/checks", "POST /api/hrm/rosters/{id:guid}/copy-forward", "PUT /api/hrm/rosters/{id:guid}/days",
            "POST /api/hrm/rosters/{id:guid}/publish", "POST /api/hrm/rosters/{id:guid}/ready", "DELETE /api/hrm/rosters/{id:guid}", "GET /api/hrm/shifts/planned", "GET /api/hrm/attendance/duty-places",
            "GET /api/hrm/field-duty-assignments/sites", "POST /api/hrm/shifts", "PUT /api/hrm/shifts/{id:guid}",
        ],
        ["Work-time trails and field journeys: places, times and notices."] =
        [
            "GET /api/hrm/attendance/journey-assignments", "POST /api/hrm/attendance/journey-assignments", "POST /api/hrm/attendance/journey-assignments/preview",
            "POST /api/hrm/attendance/journey-assignments/{id:guid}/change", "POST /api/hrm/attendance/journey-assignments/{id:guid}/end", "GET /api/hrm/attendance/journeys",
            "GET /api/hrm/attendance/journeys/people", "GET /api/hrm/trails/assignments", "POST /api/hrm/trails/assignments", "POST /api/hrm/trails/assignments/preview",
            "POST /api/hrm/trails/assignments/{id:guid}/change", "POST /api/hrm/trails/assignments/{id:guid}/end", "GET /api/hrm/trails/notices", "POST /api/hrm/trails/notices",
            "POST /api/hrm/trails/notices/publish", "GET /api/hrm/trails/people", "GET /api/hrm/trails/person", "GET /api/hrm/trails/policy", "POST /api/hrm/trails/policy",
            "GET /api/hrm/trails/team", "GET /api/hrm/trails/use", "POST /api/hrm/trails/use/acknowledge",
        ],
        ["Leave in days and hours: requests, balances, the calendar and its reports; its value in money (leave/liability) asks the gate."] =
        [
            "POST /api/hrm/leave-ledger/{id:guid}/reverse", "POST /api/hrm/leave-types", "PUT /api/hrm/leave-types/{id:guid}", "POST /api/hrm/leave-year-end-runs/{id:guid}/confirm",
            "POST /api/hrm/leave-year-end-runs/{id:guid}/rollback", "POST /api/hrm/leave-year-end-runs/prepare", "GET /api/hrm/leave-year-end-runs/preparations/{id:guid}",
            "POST /api/hrm/leave-postings", "GET /api/hrm/leave-postings/{id:guid}", "GET /api/hrm/leave/reports", "GET /api/hrm/leave/reports/{code}",
        ],
        ["The person's record and its catalogues: names, contacts, job, dates, papers by title; identity numbers and accounts are masked, and the full number asks its own gate."] =
        [
            "GET /api/hrm/alumni", "POST /api/hrm/bulk-updates", "POST /api/hrm/bulk-updates/{id:guid}/apply", "POST /api/hrm/bulk-updates/{id:guid}/cancel",
            "POST /api/hrm/bulk-updates/{id:guid}/rollback", "POST /api/hrm/bulk-updates/{id:guid}/submit", "GET /api/hrm/checklist-setup/templates",
            "POST /api/hrm/checklist-setup/templates", "DELETE /api/hrm/checklist-setup/templates/{id:guid}", "GET /api/hrm/checklist-setup/templates/{id:guid}",
            "PUT /api/hrm/checklist-setup/templates/{id:guid}", "POST /api/hrm/checklist-tasks/{id:guid}/waive", "POST /api/hrm/checklists/{id:guid}/cancel",
            "POST /api/hrm/contracts/{id:guid}/renew", "POST /api/hrm/document-requests", "POST /api/hrm/document-types", "PUT /api/hrm/document-types/{code}",
            "POST /api/hrm/documents/{id:guid}/reject", "POST /api/hrm/documents/{id:guid}/verify", "GET /api/hrm/duplicates", "POST /api/hrm/duplicates/{id:guid}/distinct",
            "POST /api/hrm/employments", "POST /api/hrm/employments/{id:guid}/attendance-days/process", "GET /api/hrm/employments/{id:guid}/attendance-sites",
            "GET /api/hrm/employments/{id:guid}/bank-accounts", "POST /api/hrm/employments/{id:guid}/bank-accounts", "GET /api/hrm/employments/{id:guid}/buddies",
            "POST /api/hrm/employments/{id:guid}/buddies", "POST /api/hrm/employments/{id:guid}/buddies/end", "POST /api/hrm/employments/{id:guid}/checklists",
            "POST /api/hrm/employments/{id:guid}/contracts", "POST /api/hrm/employments/{id:guid}/events", "POST /api/hrm/employments/{id:guid}/events/check",
            "GET /api/hrm/employments/{id:guid}/feedback", "POST /api/hrm/employments/{id:guid}/id-cards", "POST /api/hrm/employments/{id:guid}/leave-ledger",
            "GET /api/hrm/employments/{id:guid}/leave-recompute", "POST /api/hrm/employments/{id:guid}/leave-transfer", "POST /api/hrm/employments/{id:guid}/primary",
            "POST /api/hrm/employments/{id:guid}/probation/confirm", "POST /api/hrm/employments/{id:guid}/probation/extend", "POST /api/hrm/employments/{id:guid}/probation/not-confirm",
            "POST /api/hrm/employments/{id:guid}/rehire", "GET /api/hrm/employments/{id:guid}/statutory-registrations", "POST /api/hrm/employments/{id:guid}/statutory-registrations",
            "GET /api/hrm/employments/{id:guid}/task-activity", "POST /api/hrm/employments/{id:guid}/transfer", "POST /api/hrm/employments/{id:guid}/transfer/check",
            "DELETE /api/hrm/employments/{id:guid}/user", "PUT /api/hrm/employments/{id:guid}/user", "PUT /api/hrm/employments/{id:guid}/custom", "POST /api/hrm/id-cards/{id:guid}/end", "GET /api/hrm/id-cards/{id:guid}/file",
            "POST /api/hrm/id-cards/{id:guid}/replace", "GET /api/hrm/person-catalogue", "POST /api/hrm/persons", "PUT /api/hrm/persons/{id:guid}",
            "POST /api/hrm/persons/{id:guid}/addresses", "DELETE /api/hrm/persons/{id:guid}/addresses/{rowId:guid}", "PUT /api/hrm/persons/{id:guid}/addresses/{rowId:guid}",
            "POST /api/hrm/persons/{id:guid}/contacts", "DELETE /api/hrm/persons/{id:guid}/contacts/{rowId:guid}", "PUT /api/hrm/persons/{id:guid}/contacts/{rowId:guid}",
            "POST /api/hrm/persons/{id:guid}/identifiers", "DELETE /api/hrm/persons/{id:guid}/identifiers/{rowId:guid}", "PUT /api/hrm/persons/{id:guid}/identifiers/{rowId:guid}",
            "POST /api/hrm/persons/{id:guid}/merge", "POST /api/hrm/persons/{id:guid}/qualifications", "DELETE /api/hrm/persons/{id:guid}/qualifications/{rowId:guid}",
            "PUT /api/hrm/persons/{id:guid}/qualifications/{rowId:guid}", "POST /api/hrm/persons/{id:guid}/relations", "DELETE /api/hrm/persons/{id:guid}/relations/{rowId:guid}",
            "PUT /api/hrm/persons/{id:guid}/relations/{rowId:guid}", "POST /api/hrm/privacy-requests", "POST /api/hrm/privacy-requests/{id:guid}/complete", "GET /api/hrm/privacy/categories",
            "POST /api/hrm/privacy/preview", "GET /api/hrm/probations", "POST /api/hrm/probations/{id:guid}/proposal", "GET /api/hrm/probations/{id:guid}/review-form", "POST /api/hrm/probations/{id:guid}/review-form", "DELETE /api/hrm/statutory-registrations/{id:guid}",
            "PUT /api/hrm/statutory-registrations/{id:guid}",
        ],
        ["Letters by kind, state and whether they state the salary; the letter itself and its file ask the gate."] =
        [
            "POST /api/hrm/letter-types", "PUT /api/hrm/letter-types/{code}", "POST /api/hrm/letters", "POST /api/hrm/letters/from-event/{eventId:guid}",
            "POST /api/hrm/letters/{id:guid}/cancel", "POST /api/hrm/letters/{id:guid}/issue", "POST /api/hrm/letters/{id:guid}/submit", "PUT /api/hrm/letters/{id:guid}/text",
        ],
        ["Leaving: dates, reasons, states, clearance and exit data; the settlement asks the gate."] =
        [
            "PUT /api/hrm/separations/{id:guid}/exit-data", "POST /api/hrm/separations/{id:guid}/reverse", "POST /api/hrm/separations/{id:guid}/end-sign-in",
        ],
        ["Performance: goals, reviews, ratings, calibration, improvement plans, check-ins and succession; a raise that follows asks the gate."] =
        [
            "GET /api/hrm/improvement-plans", "POST /api/hrm/improvement-plans", "POST /api/hrm/improvement-plans/items/{id:guid}/result",
            "POST /api/hrm/improvement-plans/{id:guid}/activate", "POST /api/hrm/improvement-plans/{id:guid}/cancel", "POST /api/hrm/improvement-plans/{id:guid}/close",
            "POST /api/hrm/improvement-plans/{id:guid}/items", "GET /api/hrm/performance/cycles", "POST /api/hrm/performance/cycles", "GET /api/hrm/performance/cycles/{id:guid}",
            "PUT /api/hrm/performance/cycles/{id:guid}", "POST /api/hrm/performance/cycles/{id:guid}/advance", "GET /api/hrm/performance/cycles/{id:guid}/calibration",
            "POST /api/hrm/performance/cycles/{id:guid}/calibration/adjustments", "PUT /api/hrm/performance/cycles/{id:guid}/calibration/guideline",
            "POST /api/hrm/performance/cycles/{id:guid}/close", "POST /api/hrm/performance/cycles/{id:guid}/open", "PUT /api/hrm/performance/cycles/{id:guid}/outcome-rules",
            "GET /api/hrm/performance/cycles/{id:guid}/outcomes", "POST /api/hrm/performance/cycles/{id:guid}/participants",
            "POST /api/hrm/performance/cycles/{id:guid}/participants/generate", "GET /api/hrm/performance/cycles/{id:guid}/talent-grid",
            "PUT /api/hrm/performance/cycles/{id:guid}/talent-grid/rules", "PUT /api/hrm/performance/cycles/{id:guid}/talent-grid/{employmentId:guid}",
            "POST /api/hrm/performance/participants/{id:guid}/exclude", "POST /api/hrm/performance/participants/{id:guid}/include",
            "POST /api/hrm/performance/participants/{id:guid}/signoff-request",
        ],
        ["Project timesheets: hours, projects, clients and who may book on them; the tables have no room for money (D-43, R-2730, held by TimesheetTests)."] =
        [
            "GET /api/hrm/timesheet-projects/{id:guid}/members", "PUT /api/hrm/timesheet-projects/{id:guid}/members", "GET /api/hrm/timesheet-reports/{code}",
        ],
        ["Field tasks: titles, places, times, evidence and states."] =
        [
            "GET /api/hrm/task-activities", "GET /api/hrm/task-recurrences", "POST /api/hrm/task-recurrences", "PUT /api/hrm/task-recurrences/{id:guid}",
            "POST /api/hrm/task-recurrences/{id:guid}/stop",
            "GET /api/hrm/task-map", "GET /api/hrm/task-reports/{code}", "GET /api/hrm/task-setup/export", "POST /api/hrm/task-setup/import", "GET /api/hrm/task-templates",
            "POST /api/hrm/task-templates", "GET /api/hrm/task-templates/{id:guid}", "POST /api/hrm/task-templates/{id:guid}/retire", "POST /api/hrm/task-templates/{id:guid}/versions",
            "GET /api/hrm/task-types", "POST /api/hrm/task-types", "GET /api/hrm/task-types/{id:guid}", "POST /api/hrm/task-types/{id:guid}/retire",
            "POST /api/hrm/task-types/{id:guid}/versions", "GET /api/hrm/tasks", "POST /api/hrm/tasks", "GET /api/hrm/tasks/{id:guid}", "PUT /api/hrm/tasks/{id:guid}",
            "POST /api/hrm/tasks/{id:guid}/assign", "POST /api/hrm/tasks/{id:guid}/assignment-check", "POST /api/hrm/tasks/{id:guid}/cancel", "POST /api/hrm/tasks/{id:guid}/close",
            "POST /api/hrm/tasks/{id:guid}/comments", "GET /api/hrm/tasks/{id:guid}/history", "POST /api/hrm/tasks/{id:guid}/hold", "POST /api/hrm/tasks/{id:guid}/reassign",
            "POST /api/hrm/tasks/{id:guid}/refresh-assignees", "POST /api/hrm/tasks/{id:guid}/reopen", "POST /api/hrm/tasks/{id:guid}/resume", "GET /api/hrm/tasks/{id:guid}/submissions",
        ],
        ["Cases, helpdesk, announcements, polls, surveys, forms, policies to read: texts and states."] =
        [
            "GET /api/hrm/case-people", "GET /api/hrm/case-types", "POST /api/hrm/case-types", "GET /api/hrm/case-types/openable", "GET /api/hrm/case-types/{id:guid}", "POST /api/hrm/case-types/{id:guid}/retire",
            "POST /api/hrm/case-types/{id:guid}/versions", "GET /api/hrm/cases", "POST /api/hrm/cases", "GET /api/hrm/cases/{id:guid}", "GET /api/hrm/cases/{id:guid}/actions",
            "POST /api/hrm/cases/{id:guid}/actions/{actionId:guid}/resolve", "POST /api/hrm/cases/{id:guid}/appeal", "POST /api/hrm/cases/{id:guid}/close",
            "POST /api/hrm/cases/{id:guid}/decision", "POST /api/hrm/cases/{id:guid}/declaration", "GET /api/hrm/cases/{id:guid}/exports", "POST /api/hrm/cases/{id:guid}/exports",
            "POST /api/hrm/cases/{id:guid}/exports/{exportId:guid}/decide", "POST /api/hrm/cases/{id:guid}/legal-hold", "GET /api/hrm/cases/{id:guid}/members",
            "POST /api/hrm/cases/{id:guid}/members", "POST /api/hrm/cases/{id:guid}/members/{memberId:guid}/remove", "GET /api/hrm/cases/{id:guid}/notes",
            "POST /api/hrm/cases/{id:guid}/notes", "POST /api/hrm/cases/{id:guid}/notes/{noteId:guid}/documents", "POST /api/hrm/cases/{id:guid}/records",
            "POST /api/hrm/cases/{id:guid}/reporter-messages", "POST /api/hrm/cases/{id:guid}/stage", "GET /api/hrm/cases/{id:guid}/stage-log", "GET /api/hrm/cases/{id:guid}/verify",
            "POST /api/hrm/cases/{id:guid}/withdraw", "GET /api/hrm/engagement/announcements", "POST /api/hrm/engagement/announcements", "PUT /api/hrm/engagement/announcements/{id:guid}",
            "POST /api/hrm/engagement/announcements/{id:guid}/publish", "GET /api/hrm/engagement/announcements/{id:guid}/tracking",
            "POST /api/hrm/engagement/announcements/{id:guid}/withdraw", "GET /api/hrm/engagement/polls", "POST /api/hrm/engagement/polls", "POST /api/hrm/engagement/polls/{id:guid}/close",
            "POST /api/hrm/engagement/polls/{id:guid}/open", "GET /api/hrm/engagement/polls/{id:guid}/results", "GET /api/hrm/engagement/surveys", "POST /api/hrm/engagement/surveys",
            "POST /api/hrm/engagement/surveys/{id:guid}/close", "POST /api/hrm/engagement/surveys/{id:guid}/open", "GET /api/hrm/engagement/surveys/{id:guid}/results",
            "POST /api/hrm/form-versions/{id:guid}/publish", "PUT /api/hrm/form-versions/{id:guid}/schema", "POST /api/hrm/forms", "PUT /api/hrm/forms/{id:guid}",
            "GET /api/hrm/forms/{id:guid}/detail", "POST /api/hrm/forms/{id:guid}/retire", "POST /api/hrm/forms/{id:guid}/versions", "GET /api/hrm/helpdesk/canned",
            "POST /api/hrm/helpdesk/canned", "POST /api/hrm/helpdesk/canned/{id:guid}/retire", "POST /api/hrm/helpdesk/categories", "PUT /api/hrm/helpdesk/categories/{id:guid}",
            "POST /api/hrm/helpdesk/categories/{id:guid}/retire", "POST /api/hrm/helpdesk/kb", "POST /api/hrm/helpdesk/kb/{id:guid}/publish", "POST /api/hrm/helpdesk/kb/{id:guid}/retire",
            "POST /api/hrm/helpdesk/kb/{id:guid}/versions", "GET /api/hrm/helpdesk/queue-tickets", "GET /api/hrm/helpdesk/queues", "POST /api/hrm/helpdesk/queues",
            "DELETE /api/hrm/helpdesk/queues/{id:guid}/members/{userId:guid}", "POST /api/hrm/helpdesk/queues/{id:guid}/members/{userId:guid}", "GET /api/hrm/helpdesk/report",
            "POST /api/hrm/helpdesk/tickets/{id:guid}/assign", "POST /api/hrm/helpdesk/tickets/{id:guid}/links", "POST /api/hrm/helpdesk/tickets/{id:guid}/merge",
            "POST /api/hrm/helpdesk/tickets/{id:guid}/status", "GET /api/hrm/my/case-invitations", "GET /api/hrm/policy-publications", "POST /api/hrm/policy-publications",
            "GET /api/hrm/policy-publications/{id:guid}", "PUT /api/hrm/policy-publications/{id:guid}", "POST /api/hrm/policy-publications/{id:guid}/new-version",
            "POST /api/hrm/policy-publications/{id:guid}/publish", "GET /api/hrm/policy-publications/{id:guid}/report", "POST /api/hrm/policy-publications/{id:guid}/withdraw",
            "GET /api/hrm/service-requests/queue", "POST /api/hrm/service-requests/{id:guid}/status",
            "PUT /api/hrm/engagement/polls/{id:guid}", "DELETE /api/hrm/engagement/polls/{id:guid}", "PUT /api/hrm/engagement/surveys/{id:guid}", "DELETE /api/hrm/engagement/surveys/{id:guid}",
        ],
        ["One's own pages (G14): a changed entry, colleagues' birthdays without a year and how dates show."] =
        [
            "GET /api/hrm/me/birthdays", "GET /api/hrm/me/date-display", "PUT /api/hrm/me/change-requests/{id:guid}",
        ],
        ["Things and rooms: tags, dates and states. The recovery value asks the gate."] =
        [
            "POST /api/hrm/assets", "POST /api/hrm/assets/consumables/issue", "GET /api/hrm/assets/employments/{id:guid}", "GET /api/hrm/assets/entitlements",
            "PUT /api/hrm/assets/entitlements", "POST /api/hrm/assets/import", "POST /api/hrm/assets/issues/{id:guid}/lost", "POST /api/hrm/assets/issues/{id:guid}/return",
            "GET /api/hrm/assets/link-report", "GET /api/hrm/assets/migration-template", "POST /api/hrm/assets/resources", "POST /api/hrm/assets/resources/{id:guid}/retire",
            "GET /api/hrm/assets/types", "POST /api/hrm/assets/types", "POST /api/hrm/assets/types/{id:guid}/retire", "PUT /api/hrm/assets/{id:guid}", "POST /api/hrm/assets/{id:guid}/issue",
            "POST /api/hrm/assets/{id:guid}/retire",
        ],
        ["Filings, registers by name and due dates; a register's rows and a return's file ask the gate."] =
        [
            "GET /api/hrm/compliance/obligations", "POST /api/hrm/compliance/obligations", "DELETE /api/hrm/compliance/obligations/{id:guid}",
            "GET /api/hrm/compliance/obligations/{id:guid}", "PUT /api/hrm/compliance/obligations/{id:guid}", "POST /api/hrm/compliance/obligations/{id:guid}/generate",
            "GET /api/hrm/compliance/registers/catalogue", "GET /api/hrm/compliance/returns", "POST /api/hrm/compliance/returns/generate", "GET /api/hrm/compliance/returns/{id:guid}",
            "GET /api/hrm/compliance/risk", "GET /api/hrm/compliance/summary", "GET /api/hrm/compliance/tasks", "POST /api/hrm/compliance/tasks/{id:guid}/assign",
            "POST /api/hrm/compliance/tasks/{id:guid}/file", "POST /api/hrm/compliance/tasks/{id:guid}/not-applicable", "GET /api/hrm/compliance/template-objects",
            "GET /api/hrm/compliance/templates", "POST /api/hrm/compliance/templates", "DELETE /api/hrm/compliance/templates/{id:guid}", "GET /api/hrm/compliance/templates/{id:guid}",
            "PUT /api/hrm/compliance/templates/{id:guid}",
        ],
        ["Workspaces, team and reports of HR: people, days, dates and counts, never an amount."] =
        [
            "GET /api/hrm/hr-dashboard", "GET /api/hrm/hr-reports/{code}", "GET /api/hrm/mobile-reports/{code}", "GET /api/hrm/report-catalogue",
            "POST /api/hrm/report-catalogue/{code}/clone", "GET /api/hrm/team/calendar", "GET /api/hrm/team/members", "GET /api/hrm/team/requests", "GET /api/hrm/team/service-kinds",
            "GET /api/hrm/team/today", "POST /api/hrm/team/{employmentId:guid}/change-requests", "GET /api/hrm/team/{employmentId:guid}/change-rules",
            "POST /api/hrm/team/{employmentId:guid}/service-requests", "GET /api/hrm/workspaces/hr/workforce", "GET /api/hrm/workspaces/{workspace}",
        ],
    };
}
