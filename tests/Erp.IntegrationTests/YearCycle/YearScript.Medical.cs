namespace Erp.IntegrationTests.YearCycle;

/// <summary>A medical bill under a benefit plan: the day of the treatment (it is sent and decided that day), what it cost, and whether payroll or a payment run of its own pays it.</summary>
internal sealed record Treatment(DateOnly On, decimal Billed, bool ThroughPayroll);

/// <summary>Medical claims (G8, CR-236; FR-HRM-CMP-05, R-3310, R-3312): a plan with a TEST yearly limit that pays with the salary, and one without a limit whose claims a payment run pays.</summary>
internal sealed partial class YearScript
{
    private static IEnumerable<Story> Medical()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("MEDICAL", "Medical bills: one with the salary, one cut off by the yearly limit, one by a payment run, and one in the next benefit year", old, [Since(old, 54_000m)])
        {
            Treatments =
            [
                new Treatment(Day(2031, 9, 10), 7_500.25m, true),
                new Treatment(Day(2032, 2, 11), 4_000m, true), // 2,499.75 are left of 10,000
                new Treatment(Day(2032, 4, 14), 3_300.30m, false),
                new Treatment(Day(2032, 7, 12), 6_000.10m, true), // the next benefit year began on 1 July
            ],
        };
    }
}
