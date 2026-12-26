namespace Erp.IntegrationTests.YearCycle;

/// <summary>The book's page on early salary (CR-201; R-2096, R-2098, R-2100 to R-2102, R-2105): the early payment, what the month's own payroll takes back, and what is carried on.</summary>
internal sealed partial class YearBook
{
    private readonly Dictionary<string, List<(DateOnly Month, decimal Left)>> _early = new(StringComparer.Ordinal);

    /// <summary>
    /// The month as it looks on the day of the early payment: what happened by then, and every later day as an ordinary working day (leave of a later day is not known to it). A share of that
    /// net is paid; tax and contributions of the picture are not taken, the month's own payroll does that once.
    /// </summary>
    private void PayEarly(Story s, DateOnly month, Dictionary<DateOnly, (decimal Basic, decimal House)> paid, List<Slip> mine)
    {
        foreach (var early in s.Early.Where(e => e.Month == month))
        {
            var asKnown = s with { Leave = [.. s.Leave.Where(l => l.First <= early.On)] };
            var picture = Full(asKnown, month, Runs.Regular, Known(s, early.On), new(paid), mine);
            var slip = new Slip(s.Key, month, Runs.Early);
            slip.Add(Parts.EarlyPaid, Money(picture.Net * early.SharePercent / 100m));
            mine.Add(slip);
            _early.TryAdd(s.Key, []);
            _early[s.Key].Add((month, slip.Net));
        }
    }

    /// <summary>The payroll takes back what was paid early, the oldest first and never more than the net: what is left over waits for the next month. The line names the month it was paid for.</summary>
    private void TakeEarlyBack(Slip slip)
    {
        if (_early.GetValueOrDefault(slip.Person) is not { } open)
        {
            return;
        }

        foreach (var (month, left) in open.ToList())
        {
            var taken = Math.Min(left, slip.Net);
            slip.Add(Parts.EarlyTaken, taken, month == slip.Month ? null : month);
            open[open.IndexOf((month, left))] = (month, left - taken);
        }

        open.RemoveAll(e => e.Left == 0m);
    }
}
