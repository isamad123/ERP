namespace Erp.IntegrationTests.YearCycle;

/// <summary>The tie-out in the report (slice S1.83c, R-2375): first every month with a word, then the month's table with the amounts of each book.</summary>
internal static partial class YearReport
{
    private static IEnumerable<(string Company, IReadOnlyList<TieOutRow> Rows)> Tables(YearOutcome o, DateOnly month)
    {
        if (o.Checks.SingleOrDefault(c => c.Id == "11" && c.Month == month) is not { } check)
        {
            yield break;
        }

        yield return (o.Second is null ? "The company" : "The first company", check.TieOut);
        if (o.Second is not null)
        {
            yield return ("The second company", check.SecondTieOut);
        }
    }

    private static List<Block> TieOutOfTheYear(YearOutcome o, List<DateOnly> months)
    {
        var rows = months.SelectMany(m => Tables(o, m).Select(t => (Month: m, t.Company, t.Rows))).Where(t => t.Rows.Count > 0).ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        return
        [
            new("h2", "Do the books of each month agree?"),
            new("p", "For every month: what the payslips, the journal, the bank files and the ledgers say about the same money. The amounts are below, month by month. This compares the system with itself; whether the amounts are right is what the other checks ask."),
            new("table", string.Empty,
            [
                ["Month", "Company", "Result", "Kinds of money compared", "Do not agree"],
                .. rows.Select(t => (IReadOnlyList<string>)[YearScript.Name(t.Month), t.Company, t.Rows.All(r => r.Agrees) ? Pass : Fail, N(t.Rows.Count), t.Rows.All(r => r.Agrees) ? "none" : string.Join("; ", t.Rows.Where(r => !r.Agrees).Select(r => $"{r.What}: {MonthCheck.Text(r.Difference)}"))]),
            ]),
        ];
    }

    private static IEnumerable<Block> TieOutOf(YearOutcome o, DateOnly month)
    {
        foreach (var (company, rows) in Tables(o, month).Where(t => t.Rows.Count > 0))
        {
            yield return new("p", $"{company}, what each book says:");
            yield return new("table", string.Empty,
            [
                ["Money", "Payslips", "Journal", "Bank files and cash", "Ledger or list", "Difference", "Result"],
                .. rows.Select(r => (IReadOnlyList<string>)[r.What, .. YearTieOut.Books.Select(b => r.Of(b) is { } amount ? MonthCheck.Text(amount) : "-"), MonthCheck.Text(r.Difference), r.Agrees ? Pass : Fail]),
            ]);
        }
    }
}
