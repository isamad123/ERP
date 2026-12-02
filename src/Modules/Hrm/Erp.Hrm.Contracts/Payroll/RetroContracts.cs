namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Names of the retroactive differences of slice S1.39a (CR-112 S1.39a detail; FR-HRM-PAY-06, -16, -33, FR-XM-26): the input provider that carries pending
/// <c>hrm.retro_adjustments</c> into the next open regular run as arrears lines, the consumer that works out a cause's differences, the job payroll runs on demand and
/// the event that says differences were written.
/// </summary>
public static class RetroCodes
{
    /// <summary>The input provider of pending retroactive adjustments (<see cref="PayInputItem.Provider"/>).</summary>
    public const string Provider = "retro";

    /// <summary>The input source of its items (<see cref="PayInputItem.Source"/>; the item's <see cref="PayInputItem.SourceId"/> is the adjustment).</summary>
    public const string Source = "hrm.retro_adjustments";

    /// <summary>The consumer of the causes (a backdated compensation change, an approved attendance or leave adjustment, a backdated employment change).</summary>
    public const string Consumer = "hrm.retro_causes";

    /// <summary>The job that works out the differences of a company's (or one employee's) locked periods from a date, on demand.</summary>
    public const string Job = "hrm.retro_calculate";
}

/// <summary>Events of the retroactive differences in <c>hrm.outbox_messages</c> (slice S1.39a; never an amount).</summary>
public static class RetroEvents
{
    /// <summary>
    /// Differences of locked periods were worked out for one employee and one cause: {employmentId, companyId, causeType, causeId, payPeriodIds (the periods
    /// worked out), adjustments (rows written), incomplete (periods that could not be worked out), link}. Ids and counts only, never an amount (GHR-06).
    /// </summary>
    public const string Calculated = "hrm.pay.retro_calculated";

    /// <summary>
    /// A locked period of an employee could not be worked out again (review S1.39a finding 3: an overtime rate missing, an incomplete calculation, no stored
    /// snapshot); payroll is told so the cause is fixed and the job <c>hrm.retro_calculate</c> run again: {employment_id, employee_no, company_id, cause_type,
    /// periods (how many), problems (keys), link}. Never an amount.
    /// </summary>
    public const string Incomplete = "hrm.pay.retro_incomplete";

    public const string AggregateType = "hrm.employment";
}
