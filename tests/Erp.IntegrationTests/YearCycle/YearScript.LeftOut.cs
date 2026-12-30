namespace Erp.IntegrationTests.YearCycle;

/// <summary>Claims beside the salary (G29, R-3931; FR-HRM-EXP-05, FR-XM-27): two claims of one month paid on two ways, and a claim of somebody whom payroll leaves out of that month.</summary>
internal sealed partial class YearScript
{
    private static IEnumerable<Story> LeftOut()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("TWO-CLAIMS", "Two expense claims in one month: one comes with the salary, the other by a payment run", old, [Since(old, 51_000m)])
        {
            Claims = [new Claim(Day(2032, 3, 8), 1_111.25m, true), new Claim(Day(2032, 3, 15), 2_222.50m, false)],
        };
        yield return new Story("LEFT-OUT", "Payroll leaves the person out of January, on purpose and for good; January's claim comes with February's salary", old, [Since(old, 47_000m)])
        {
            Claims = [new Claim(Day(2032, 1, 12), 1_900.40m, true)], LeftOutOf = Day(2032, 1, 1),
        };
    }
}
