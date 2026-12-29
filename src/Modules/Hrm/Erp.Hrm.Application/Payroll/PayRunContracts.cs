using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// Body of <c>POST /api/hrm/pay-runs</c>: the pay group and the period of a run. S1.39b (Build item 6): <paramref name="Kind"/> (default <c>regular</c>) may be an
/// off-cycle kind (<c>correction</c>, <c>advance</c>, <c>final_settlement</c>; a <c>bonus</c> run is made by its released bonus batch) with its employees
/// (<paramref name="EmploymentIds"/>, or the kind's rule when empty) and, for an advance run, the component that pays the advances. S1.62b: an <c>expense_payment</c> run
/// names the approved claims it pays (<paramref name="ClaimIds"/>, every waiting one of the pay group when empty; needs <c>hrm.pay.expense_payment.create</c>), a
/// <c>held_release</c> run the released holds (<paramref name="HoldIds"/>, every waiting one when empty) and the pass-through component (<paramref name="ReleaseComponentId"/>;
/// needs <c>hrm.pay.hold.manage</c>). S1.82a: an <c>early_salary</c> run takes its terms in <paramref name="EarlySalary"/> (CR-201).
/// </summary>
public sealed record PayRunCreateRequest(Guid? PayGroupId, Guid? PayPeriodId, string? Kind = null, IReadOnlyList<Guid>? EmploymentIds = null, Guid? AdvanceComponentId = null,
    IReadOnlyList<Guid>? ClaimIds = null, IReadOnlyList<Guid>? HoldIds = null, Guid? ReleaseComponentId = null,
    EarlySalaryInput? EarlySalary = null);

/// <summary>
/// Body of <c>POST /api/hrm/pay-runs/{id}/calculate</c>: whether the attendance lock may accept days not processed and open exceptions (FR-XM-26; the
/// counts are recorded on the attendance period), and why (<paramref name="Reason"/>, S1.86b: optional, at most 1,000 characters; kept with the lock).
/// </summary>
public sealed record PayRunCalculateRequest(bool AcceptOpenItems = false, string? Reason = null);

/// <summary>
/// Body of <c>POST /api/hrm/pay-runs/{id}/recalculate</c> (slice S1.35b Build item 11): the employments to calculate again (all the run's employees
/// when empty), whether from a fresh snapshot (else each employee's stored one), and the lock's flag and reason as for a calculation.
/// </summary>
public sealed record PayRunRecalculateRequest(IReadOnlyList<Guid>? EmploymentIds = null, bool FreshSnapshot = false, bool AcceptOpenItems = false, string? Reason = null);

/// <summary>
/// Payroll runs (slice S1.35a Build items 2 to 7, S1.35b items 8 to 11): create a regular run of a pay group and period, calculate it (lock the period's
/// attendance and leave first, then the job <c>hrm.payroll_calculate</c> snapshots and calculates every employee in chunks, in lanes; employees that
/// cannot be calculated are listed and the run does not finish), recalculate some or all of its employees, cancel a calculation, and read the run with
/// its progress, its results and a result's trace. Amounts are salary-class data (GHR-06).
/// </summary>
public interface IPayRunService
{
    Task<PeopleResult> CreateAsync(PayRunCreateRequest request, CancellationToken cancellationToken);

    /// <summary>Locks the period first (FR-XM-26), then queues the calculation's lanes; answers 202 with the request and its job runs.</summary>
    Task<PeopleResult> CalculateAsync(Guid runId, PayRunCalculateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The recalculation hook (Build item 11; the stage rules of when it may be used are S1.38's): the listed employees (all when none) are calculated
    /// again from their stored snapshots or fresh ones; their earlier results are replaced as new row versions (the audit log keeps every version) and
    /// the run is calculated again when every employee has a result. Refused once the run is locked (PAY-33).
    /// </summary>
    Task<PeopleResult> RecalculateAsync(Guid runId, PayRunRecalculateRequest request, CancellationToken cancellationToken);

    /// <summary>Asks the running calculation of the run to stop at its next chunk (results saved so far stay; a later calculation goes on).</summary>
    Task<PeopleResult> CancelCalculationAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>The run with its counts and the progress of its last calculation (lanes, job states, employees done).</summary>
    Task<PeopleResult> GetAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>The run's results with their lines (one employment when given), inside the caller's data scope, amounts by the field class.</summary>
    Task<PeopleResult> ResultsAsync(Guid runId, Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>
    /// A page of the run's results in employee-number order (S1.52b, CR-130 b, R-525): <paramref name="limit"/> results from <paramref name="offset"/>, the answer adds <c>more</c> and
    /// <c>next</c>; without a limit the whole run as before. <paramref name="search"/> keeps the results whose employee number contains it.
    /// </summary>
    Task<PeopleResult> ResultsAsync(Guid runId, Guid? employmentId, int? limit, int? offset, string? search, CancellationToken cancellationToken);

    /// <summary>The trace of one result (FR-HRM-PAY-32): needs <c>hrm.pay.trace.read</c>, the data scope of the result and the salary field class.</summary>
    Task<PeopleResult> TraceAsync(Guid resultId, CancellationToken cancellationToken);
}

/// <summary>One one-time input: employment, period, component, an amount or units (paid at the component's rate), the source type and its id.</summary>
public sealed record PayInputLine(Guid? EmploymentId, Guid? PayPeriodId, Guid? ComponentId, decimal? Amount, decimal? Units, string? SourceType, Guid? SourceId);

/// <summary>Body of <c>POST /api/hrm/pay-inputs</c>: the inputs to add together (all or none).</summary>
public sealed record PayInputsRequest(IReadOnlyList<PayInputLine>? Items);

/// <summary>
/// One-time payroll inputs (slice S1.35a Build item 1, ruling Q5; FR-HRM-PAY-07, -08): the validated bulk insert of <c>hrm.pay_inputs</c> rows (bonuses,
/// incentives, deductions, adjustments; the import centre writes through the same checks) and the cancellation of an input no run has used.
/// </summary>
public interface IPayInputService
{
    Task<PeopleResult> AddAsync(PayInputsRequest request, Guid? importBatchId, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid inputId, CancellationToken cancellationToken);

    /// <summary>How many entries and cancellations of a pay period wait for a second person (R-3415), and the caller's own ones: never for whom or how much.</summary>
    Task<PeopleResult> WaitingAsync(Guid payPeriodId, CancellationToken cancellationToken);

    /// <summary>Takes back an entry or a cancellation the caller asked for, while nobody has decided it.</summary>
    Task<PeopleResult> TakeBackAsync(Guid requestId, CancellationToken cancellationToken);

    /// <summary>The named inputs a formula may use (the catalogue for formula authors; needs the read right on pay components).</summary>
    Task<PeopleResult> InputNamesAsync(CancellationToken cancellationToken);
}
