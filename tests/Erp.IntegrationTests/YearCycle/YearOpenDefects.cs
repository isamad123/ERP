namespace Erp.IntegrationTests.YearCycle;

/// <summary>A difference the suite found in the product and that was reported (R-2120): what happens, how large it is here, and what is proposed. It stays a failure in the report until it is fixed.</summary>
internal sealed record OpenDefect(string Id, string Title, string What, string Proposal, Func<Finding, bool> Covers);

/// <summary>
/// The reported defects of the product, still open. <b>Nothing here makes a check pass.</b> The right figure stays the book's; a finding is counted as "already reported" only when the
/// stored figure is, to the last place, what the book gives with these defects repeated on purpose (<c>new YearBook(script, asBuilt: true)</c>). Any other difference is a new one. The slice
/// that fixes a defect removes it here and in the book's as-built branches; its findings then disappear by themselves.
/// </summary>
internal static class YearOpenDefects
{
    public static IReadOnlyList<OpenDefect> All { get; } =
    [
        new("D1", "A raise is paid a second time after a correction run (risk R-448)",
            "A payslip is reversed before payment and a correction run pays the month again with the right salary. The difference between the two salaries is then paid once more, as arrears, in the next month's payslip.",
            "Work out later differences against the correction run's payslip when the regular one was reversed (RetroTrueUp reads only regular runs and does not look at reversals).",
            f => f.Person == "CORRECTED" && (f.Invariant is "1c" or "2" or "5")),
        new("D2", "Money set aside for leave is recorded without a currency",
            "When a person has no leave day that would be paid out, the amount set aside for them is written in the currency \"XXX\"; when that is so for the first person written, the journal entry of the whole company is too, and it cannot be exported together with the others.",
            "Use the currency of the pay group (or of the earlier entries) when the calculation names none (LiabilityService).",
            f => f.Figure.Contains("currency", StringComparison.Ordinal)),
        new("D3", "On 31 December the money set aside for leave falls to nothing for one month",
            "The leave year end takes the carried days out on 31 December and puts them in on 1 January; the amount set aside reads the entries up to 31 December, so the carried days are missing for that one day and come back in January.",
            "Count carried days that enter on the next day as still owed on the last day of the leave year (LeaveLiabilityCalculator).",
            f => f.Figure.StartsWith("set aside for leave", StringComparison.Ordinal) && f.Month == YearScript.Day(2031, 12, 1)),
        new("D4", "Money set aside for a leaver is never released after the final settlement (risk R-468)",
            "The final settlement pays the gratuity and the leave, but the amounts set aside for them month by month stay in the books for good: the monthly calculation leaves out people who are no longer employed, and the settlement writes no closing entry. The cost stands in the journal twice.",
            "Write the closing movement when the settlement's run is locked, or let the monthly calculation bring everybody who left since the last one to nothing (LiabilityService.AccruePeriodAsync).",
            f => f.Figure.StartsWith("set aside for", StringComparison.Ordinal) && f.Person.StartsWith("LEAVER", StringComparison.Ordinal)),
        new("D5", "The tax certificate counts a separately taxed bonus and its tax twice",
            "The year-to-date figures on a payslip already include payments taxed at a rate of their own; the certificate adds them again, so it shows more taxed income and more tax than the payslips.",
            "Take the separately taxed income and tax out of the slab figures instead of adding them to the total (ReturnRules.Figures).",
            f => f.Figure.StartsWith("tax certificate", StringComparison.Ordinal) && f.Person == "BONUS"),
    ];

    /// <summary>The reported defect a finding belongs to, or null.</summary>
    public static OpenDefect? Of(Finding finding) => All.FirstOrDefault(d => d.Covers(finding));
}
