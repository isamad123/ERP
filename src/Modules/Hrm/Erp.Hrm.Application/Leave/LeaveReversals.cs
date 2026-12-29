namespace Erp.Hrm.Application.Leave;

/// <summary>
/// From which day a reversal in the leave ledger counts (R-3430). Leave moved to an earlier day used to be reversed on the first day of the new leave while its usage stayed on the later one: between the
/// two the account held days that do not exist. Entries are never changed (FR-XM-06), so whoever cuts a list of entries at a day asks here: a reversal never counts before what it takes back. Pure.
/// </summary>
public static class LeaveReversals
{
    /// <param name="date">The entry's own date.</param>
    /// <param name="reverses">The entry it takes back, if any.</param>
    /// <param name="dates">The dates of the entries of the same employment, by their id.</param>
    public static DateOnly CountsFrom(DateOnly date, Guid? reverses, IReadOnlyDictionary<Guid, DateOnly> dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        return reverses is { } id && dates.TryGetValue(id, out var taken) && taken > date ? taken : date;
    }
}
