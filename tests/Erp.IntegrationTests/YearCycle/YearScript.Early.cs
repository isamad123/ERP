namespace Erp.IntegrationTests.YearCycle;

/// <summary>A part of a month's salary paid on a day of that month: how much of what the month would pay as far as is known on that day.</summary>
internal sealed record EarlyPay(DateOnly Month, DateOnly On, decimal SharePercent);

/// <summary>
/// Early salary (CR-201, S1.82a; R-2377): part of a month's salary paid before its payroll and taken back by it, and one time more than the month pays, so that the next month takes back the rest.
/// </summary>
internal sealed partial class YearScript
{
    public static IEnumerable<Story> EarlySalary()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("EARLY", "Half of October's salary paid early; all of April's, and then three unpaid days: too much was paid, May takes it back", old, [Since(old, 50_000m)])
        {
            Early = [new EarlyPay(Day(2031, 10, 1), Day(2031, 10, 20), 50m), new EarlyPay(Day(2032, 4, 1), Day(2032, 4, 19), 100m)],
            Leave = [new LeaveAsk("LWP", Day(2032, 4, 21), Day(2032, 4, 26), Day(2032, 4, 28))],
        };
    }

    /// <summary>A few people alone, for the book's own cases and for showing one difference small.</summary>
    public static YearScript Alone(IEnumerable<Story> people, int months = 14) => new("alone", months, [.. people]);
}
