using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>Body of <c>POST /api/hrm/pay-runs/{id}/holds</c>: the employee to hold and why (slice S1.39b Build item 8).</summary>
public sealed record SalaryHoldRequest(Guid? EmploymentId, string? Reason)
{
    public const int MaxReason = 500;
}

/// <summary>A reason, for a request a second person decides (release of a hold, reversal of a result, deferral or cancellation of an adjustment).</summary>
public sealed record OffCycleReasonRequest(string? Reason)
{
    public const int MaxReason = 500;
}

/// <summary>
/// Body of <c>POST /api/hrm/salary-holds/{id}/release</c>: why, and (S1.62b) how a release after the held run's lock is paid: <c>next_regular</c> (the default: the next regular
/// run's batches) or <c>separate_run</c> ("pay now": a <c>held_release</c> run), offered only while the company's <c>hrm.pay.hold_release_mode</c> is <c>separate_run</c>.
/// </summary>
public sealed record HoldReleaseRequest(string? Reason, string? PayWith = null)
{
    public const int MaxReason = OffCycleReasonRequest.MaxReason;
}

/// <summary>
/// Salary holds (slice S1.39b Build item 8; FR-HRM-PAY-09, ruling Q3; R-179 ruling of 2026-12-01): an employee of a run that is not yet in review is held with a reason:
/// their result is calculated, approved, locked and finalized with the run, but no payment line is made for it while the hold is active (database rule). The release is
/// asked by one person and decided by a second who is not the person who held it (maker-checker, FR-XM-32); a release before the run locks gives the employee back to
/// the run; after it, the original result is paid, never recalculated, by the payment batches of the next regular run of the pay group (the payment-batch route of its
/// own is Release 1.1, CR-124). A hold of an earlier tax year is listed for HR (<c>crossesTaxYear</c>). S1.62b: the release may instead ask for a <c>held_release</c>
/// run (<see cref="HoldReleaseRequest.PayWith"/>), which pays the original result unchanged through its own stages and batch.
/// </summary>
public interface ISalaryHoldService
{
    Task<PeopleResult> HoldAsync(Guid runId, SalaryHoldRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ReleaseAsync(Guid holdId, HoldReleaseRequest request, CancellationToken cancellationToken);

    /// <summary>The holds in the caller's scope (<c>status</c> active or released, a pay group), newest first, with the held result's net by the salary class.</summary>
    Task<PeopleResult> ListAsync(string? status, Guid? payGroupId, CancellationToken cancellationToken);
}

/// <summary>
/// Reversal of one result before payment (slice S1.39b Build item 9; FR-XM-27, ruling Q6): asked with a reason by a holder of <c>hrm.pay.result.reverse</c> and approved by
/// another (maker-checker; listed on the exception report). A result of a finalized run is reversed only while no payment line of it counts (API and database), never
/// when it recovered a loan, applied a retroactive adjustment, paid out an advance or is held. On approval its payslip is superseded, the one-time inputs it used are
/// given back, the journal books its figures back, and a <c>correction</c> run pays the corrected amount with <c>corrects_result_id</c> naming it.
/// </summary>
public interface IResultReversalService
{
    Task<PeopleResult> RequestAsync(Guid resultId, OffCycleReasonRequest request, CancellationToken cancellationToken);

    /// <summary>The reversals of a run's results (or of the caller's scope), with whether a correction result names each.</summary>
    Task<PeopleResult> ListAsync(Guid? runId, CancellationToken cancellationToken);
}

/// <summary>
/// Body of the bonus batch endpoints (slice S1.39b Build item 7): the <c>bonus</c> policy, the pay period it is paid in, the day eligibility and the basis are read
/// on, and the employees HR leaves out.
/// </summary>
public sealed record BonusBatchInput(Guid? PolicyId, Guid? PayPeriodId, DateOnly? AsOf, IReadOnlyList<Guid>? ExcludedEmploymentIds = null);

/// <summary>
/// Bonus batches (slice S1.39b Build item 7; FR-HRM-PAY-08, ruling Q8): a batch is worked out from an S1.34 <c>bonus</c> policy (who it covers by its assignment rules on
/// the day, minimum service, the basis: a fixed amount, a percent or a multiple of a component of the employee's pay on the day), reviewed (the preview, salary class),
/// asked for and released by a second person (HR's review). Released, it is one-time inputs (source <c>bonus</c>, the batch id in <c>batch_id</c>) of the period's regular
/// run, or the employees and inputs of a new <c>bonus</c> run, as the policy's run kind says. No table of its own: the inputs and a stage-log entry are the batch.
/// </summary>
public interface IBonusBatchService
{
    Task<PeopleResult> PreviewAsync(BonusBatchInput input, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(BonusBatchInput input, CancellationToken cancellationToken);

    /// <summary>The released batches of a period (from their inputs): policy, target run, employees, total by the salary class.</summary>
    Task<PeopleResult> ListAsync(Guid? payPeriodId, CancellationToken cancellationToken);
}

/// <summary>Body of <c>POST /api/hrm/retro-adjustments/{id}/defer|cancel</c>: the run it is deferred from (defer only) and the reason.</summary>
public sealed record RetroAdjustmentChange(Guid? PayRunId, string? Reason);

/// <summary>
/// Pending retroactive adjustments by pay group, and their deferral or cancellation (slice S1.39b Build item 10; CR-112 S1.39a detail m): an adjustment a run cannot pay
/// is left out by the run with the warning <c>retro_waiting</c>; payroll may defer one from a run (it waits for a later run) or cancel it, each asked by one person and
/// decided by a second (maker-checker). The drill-down is the S1.39a preview, worked out at the time asked (not "caused by").
/// </summary>
public interface IRetroAdjustmentService
{
    Task<PeopleResult> ListAsync(Guid? payGroupId, string? status, CancellationToken cancellationToken);

    Task<PeopleResult> DeferAsync(Guid adjustmentId, RetroAdjustmentChange request, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid adjustmentId, RetroAdjustmentChange request, CancellationToken cancellationToken);
}

/// <summary>Cancelling an off-cycle run made by mistake before its review (slice S1.39b Build item 6): bonus, advance and correction runs; its number stays, as cancelled.</summary>
public interface IOffCycleRunService
{
    Task<PeopleResult> CancelAsync(Guid runId, OffCycleReasonRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// What an expense payment or held-salary release run of a pay group would pay (slice S1.62b Build item 13): the approved claims routed <c>payment_batch</c> no run pays yet (for the
/// period: their employees are in the pay group then; permission <c>hrm.pay.expense_payment.create</c>), and the holds released for a separate run no run pays yet (permission
/// <c>hrm.pay.hold.manage</c>). Rows in the caller's scope; amounts with the salary class only.
/// </summary>
public interface IPaymentRunQueries
{
    Task<PeopleResult> WaitingClaimsAsync(Guid payGroupId, Guid payPeriodId, CancellationToken cancellationToken);

    /// <summary>S1.62b review finding 5: with <paramref name="payPeriodId"/>, only holds a release run of that period may pay (held period on or before it).</summary>
    Task<PeopleResult> WaitingHoldsAsync(Guid payGroupId, Guid? payPeriodId, CancellationToken cancellationToken);
}
