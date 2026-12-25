namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// The kinds of a payroll run (<c>hrm.pay_runs.kind</c>; slice S1.39 Build item 6, FR-HRM-PAY-15, ruling Q4). A regular run pays a pay group's period; the off-cycle
/// kinds pay chosen employees without touching it: <c>bonus</c> (a released bonus batch), <c>advance</c> (approved advances, S1.41), <c>correction</c> (reversed
/// results paid again and retroactive adjustments) and <c>final_settlement</c> (a leaver's last period and settlement lines, S1.43). Every kind goes through the same
/// stages (S1.38) and is numbered from the same scheme (FR-XM-06).
/// </summary>
public static class PayRunKinds
{
    public const string Regular = "regular";
    public const string Bonus = "bonus";
    public const string Correction = "correction";
    public const string FinalSettlement = "final_settlement";
    public const string Advance = "advance";

    /// <summary>
    /// S1.62b (R-179, R-385, CR-124): pays approved expense claims routed <c>payment_batch</c> (FR-HRM-EXP-06): each claim's approved total is an input of its categories'
    /// reimbursement components reserved for the run, so the claim is a result of a finalized run and its payment lines keep FR-XM-27's rule unchanged.
    /// </summary>
    public const string ExpensePayment = "expense_payment";

    /// <summary>
    /// S1.62b (R-179, FR-HRM-PAY-09): pays salaries held in a locked run and released for a separate run, exactly as calculated: one pass-through line of the held result's
    /// net per hold, no recalculation, no tax and no contribution (they were worked out in the held run, FR-XM-05).
    /// </summary>
    public const string HeldRelease = "held_release";

    /// <summary>
    /// S1.82a (CR-201): pays part or all of a month's projected net before the period ends. Its result holds the payment only; the projected pay, tax and contributions are provisional and stay in
    /// the trace and on <c>hrm.early_salary_releases</c>. The period's regular run works out the true month and takes off what was paid. It locks no attendance (FR-XM-26) and is never reopened.
    /// </summary>
    public const string EarlySalary = "early_salary";

    public static IReadOnlyList<string> All { get; } = [Regular, Bonus, Correction, FinalSettlement, Advance, ExpensePayment, HeldRelease, EarlySalary];

    /// <summary>The off-cycle kinds: their employees are chosen when the run is created (by list or by the kind's rule), never by the pay group alone.</summary>
    public static IReadOnlyList<string> OffCycle { get; } = [Bonus, Correction, FinalSettlement, Advance, ExpensePayment, HeldRelease, EarlySalary];

    /// <summary>
    /// S1.82a: the kinds whose results are payments of pay another run reports (a held result's net, an early payment). A reader that adds up results by year or period (year to date, tax,
    /// contributions, certificates, rewards, returns) leaves them out, or the same pay counts twice (R-736, R-2105).
    /// </summary>
    public static IReadOnlyList<string> NotIncome { get; } = [HeldRelease, EarlySalary];

    /// <summary>
    /// S1.62b: whether a run of this kind only passes on amounts worked out elsewhere (a held result's net): its results are payments, not income, so the engine works out
    /// nothing (no structure, no statutory component) and year-to-date figures, payslip totals and certificates leave its results out (the held result already counts).
    /// </summary>
    public static bool PassThrough(string kind) => kind is HeldRelease;

    /// <summary>
    /// Whether every employee of a run of this kind is paid the period in full (structures, attendance, leave, loans): regular and final-settlement runs. A correction
    /// run pays in full only the employees whose result of the period was reversed (FR-XM-27); a bonus or advance run pays only its own inputs.
    /// </summary>
    public static bool PaysPeriod(string kind) => kind is Regular or FinalSettlement;

    /// <summary>Whether calculating a run of this kind locks the period's attendance and leave first (FR-XM-26, ruling Q4): regular and final-settlement runs only.</summary>
    public static bool LocksAttendance(string kind) => kind is Regular or FinalSettlement;
}

/// <summary>Permissions of off-cycle pay (slice S1.39b; declared in <c>Erp.Hrm.Infrastructure/Access/permissions.json</c>).</summary>
public static class OffCyclePermissions
{
    /// <summary>Hold an employee's salary in a run with a reason, and ask for a hold to be released (FR-HRM-PAY-09).</summary>
    public const string HoldManage = "hrm.pay.hold.manage";

    /// <summary>Approve somebody else's request to release a hold; never the person who held it (maker-checker, FR-XM-32).</summary>
    public const string HoldApprove = "hrm.pay.hold.approve";

    /// <summary>Ask for the reversal of one result before payment and approve somebody else's request (FR-XM-27, ruling Q6).</summary>
    public const string Reverse = "hrm.pay.result.reverse";

    /// <summary>Work out a bonus batch from a bonus policy and ask for it to be released (FR-HRM-PAY-08).</summary>
    public const string BonusManage = "hrm.pay.bonus.manage";

    /// <summary>Review and release somebody else's bonus batch (HR's review before release, slice S1.39 Build item 7).</summary>
    public const string BonusApprove = "hrm.pay.bonus.approve";

    /// <summary>Ask to defer a retroactive adjustment from a run or to cancel it, and approve somebody else's request (CR-112 S1.39a detail m).</summary>
    public const string RetroAdjust = "hrm.pay.retro.adjust";

    /// <summary>S1.62b: make an <c>expense_payment</c> run from approved claims routed <c>payment_batch</c> (with <c>hrm.pay.run.create</c>) and list the claims waiting for one.</summary>
    public const string ExpensePaymentCreate = "hrm.pay.expense_payment.create";

    public static IReadOnlyList<string> HandWritten { get; } = [HoldManage, HoldApprove, Reverse, BonusManage, BonusApprove, RetroAdjust, ExpensePaymentCreate];
}

/// <summary>Events of off-cycle pay in <c>hrm.outbox_messages</c> (slice S1.39b). Ids, counts and codes only, except where a totals list is named (journal).</summary>
public static class OffCycleEvents
{
    /// <summary>
    /// One result of a finalized run was reversed before payment (FR-XM-27): {reversal_id, result_id, pay_run_id, run_no, company_id, pay_period_id, period_end,
    /// payment_date, currency_code, reason_given, requested_by, approved_by, by_component [{component_id, code, kind, amount}], by_allocation [{component_id, department_id,
    /// cost_center_ref, project, amount}]}: the result's totals by component and cost allocation, negated by the journal (S1.45), never the employee's identity.
    /// </summary>
    public const string ResultReversed = "hrm.pay_result.reversed";

    /// <summary>
    /// A hold was released (FR-HRM-PAY-09): {hold_id, employment_id, company_id, held_from_run_id, released_by, requested_by, paid_with: "run"|"next_run"|"separate_run"}; never an
    /// amount. S1.62b: <c>separate_run</c> when the release asked for a <c>held_release</c> run.
    /// </summary>
    public const string HoldReleased = "hrm.salary_hold.released";

    /// <summary>A bonus batch was released (FR-HRM-PAY-08): {batch_id, company_id, policy_code, pay_period_id, target: "regular"|"bonus", pay_run_id, employees, requested_by, approved_by}; never an amount.</summary>
    public const string BonusBatchReleased = "hrm.pay.bonus_batch.released";
}

/// <summary>
/// An off-cycle run to create (slice S1.39b Build item 6; the hook of S1.43's final settlement). <paramref name="EmploymentIds"/> is the list of employees; empty asks for
/// the kind's rule: a correction run takes every employee of the pay group with a result of the period reversed and not yet corrected or with retroactive adjustments
/// waiting, an advance run every employee with an approved advance not yet paid out; a bonus run is made by its released batch, a final-settlement run always names its
/// employees. <paramref name="AdvanceComponentId"/>: the component an advance run pays advances with (required for that kind only).
/// </summary>
/// <remarks>
/// S1.62b (contract version 2, additive): <paramref name="SourceIds"/> names what an <c>expense_payment</c> run pays (approved claims routed <c>payment_batch</c>) or what a
/// <c>held_release</c> run pays (released holds); empty takes every one waiting in the pay group. Their employees are the run's members (<paramref name="EmploymentIds"/> is
/// then ignored). <paramref name="ReleaseComponentId"/>: the component a <c>held_release</c> run carries the held nets on (required for that kind only: an earning or
/// reimbursement component, not statutory, counted in no base, so the pass-through line is never taxed or counted twice).
/// </remarks>
public sealed record OffCycleRunCreate(Guid PayGroupId, Guid PayPeriodId, string Kind, IReadOnlyList<Guid> EmploymentIds, Guid? AdvanceComponentId = null,
    IReadOnlyList<Guid>? SourceIds = null, Guid? ReleaseComponentId = null);

/// <summary>The answer of <see cref="IOffCycleRuns.CreateAsync"/>: the run, or a refusal key with its facts (no run is created then).</summary>
public sealed record OffCycleRunOutcome(Guid? RunId, string? RunNo, IReadOnlyList<Guid> Members, string? ErrorKey = null, IReadOnlyDictionary<string, object?>? Facts = null);

/// <summary>
/// Creates an off-cycle run in process (slice S1.39b; S1.43 creates its <c>final_settlement</c> runs with it). The caller has checked the acting user's permission and
/// scope; the run is created as that user, in the caller's open transaction on the scope's HR context when there is one. The run goes through the same stages as a
/// regular run (calculate, validate, review, approve, lock) through the run endpoints. A <c>final_settlement</c> run pays each listed leaver's period in full (as the
/// regular run would) plus the inputs of every provider that serves that kind (<see cref="IPayInputProvider.Serves"/>: S1.43 registers its settlement lines that way)
/// and the leaver's pending retroactive adjustments (ruling Q7); it locks the period's attendance when calculated, like a regular run; an employee is in either the
/// regular run or a final-settlement run of a period, never both (the exclusion constraint of <c>hrm.pay_run_employees</c>).
/// </summary>
public interface IOffCycleRuns
{
    Task<OffCycleRunOutcome> CreateAsync(OffCycleRunCreate request, CancellationToken cancellationToken);
}
