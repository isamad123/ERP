namespace Erp.Hrm.Application.Leave;

/// <summary>
/// Approved leave that is still to come (CR-230, D5; FR-HRM-LVE-10): its usage stands in the ledger under its first day, so the balance of a day before it does not hold it yet, while the
/// reports add up the whole leave year. Every page shows both: the balance of the day, and what is left of it once the approved leave is taken. Pure.
/// </summary>
public static class LeaveAhead
{
    /// <summary>What approved leave after <paramref name="day"/> takes, in the type's unit, less what was given back of it; entries of one leave year.</summary>
    public static decimal Of(IEnumerable<(DateOnly Date, string Kind, decimal Quantity)> entries, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return -entries.Where(e => e.Date > day && e.Kind is ("usage" or "usage_reversal")).Sum(e => e.Quantity);
    }
}
