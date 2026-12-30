namespace Erp.IntegrationTests.YearCycle;

/// <summary>The book's page on people a payroll leaves out (G29, R-3931).</summary>
internal sealed partial class YearBook
{
    /// <summary>The month a claim is paid in: its own, or the next one when it comes with a salary the month does not pay.</summary>
    private static DateOnly MonthOfPaying(Story s, Claim claim)
    {
        var month = MonthOf(claim.MadeOn);
        return claim.ThroughPayroll && s.LeftOutOf == month ? month.AddMonths(1) : month;
    }

    /// <summary>What a person's claims pay to them in a month, and the months those claims were made in.</summary>
    public IReadOnlyList<(DateOnly MadeIn, decimal Left)> ClaimsPaid(string person, DateOnly month)
    {
        var s = _script.People.Single(p => p.Key == person);
        return [.. s.Claims.Where(c => MonthOfPaying(s, c) == month).Select(c => (MonthOf(c.MadeOn), StillPays(s, c)))];
    }
}
