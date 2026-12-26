namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// A difference the suite found in the product and that was reported (R-2120): what happens and what is proposed, or since when it is corrected. <paramref name="Corrected"/>: the
/// ruling that corrected it, or null while it is open. <paramref name="Covers"/>: the figures it made wrong.
/// </summary>
internal sealed record ReportedDefect(string Id, string Title, string What, string Proposal, string? Corrected, Func<Finding, bool> Covers);

/// <summary>
/// The reported defects of the product. <b>Nothing here makes a check pass.</b> The right figure is always the book's (R-2128).
/// <para>A corrected defect stays in the list: its case asks after every run that its figures were looked at and that none is wrong. If one is wrong again it is a new difference.</para>
/// <para>An open defect counts a finding as "already reported" only when the stored figure is, to the last place, what a second book gives that repeats the defect on
/// purpose (<c>new YearBook(script, asBuilt: true)</c>). Any other difference is new. When it is corrected, its line here gets the ruling and the book loses the repetition.</para>
/// </summary>
internal static class YearDefects
{
    public static IReadOnlyList<ReportedDefect> All { get; } =
    [
        new("D1", "A raise is paid a second time after a correction run (risk R-448)",
            "A payslip is reversed before payment and a correction run pays the month again with the right salary. The difference between the two salaries is then paid once more, as arrears, in the next month's payslip.",
            "Work out later differences against the correction run's payslip when the regular one was reversed (RetroTrueUp reads only regular runs and does not look at reversals).",
            "R-2143",
            f => f.Person == "CORRECTED" && (f.Invariant is "1c" or "2" or "5")),
        new("D2", "Money set aside for leave is recorded without a currency",
            "When a person has no leave day that would be paid out, the amount set aside for them is written in the currency \"XXX\"; when that is so for the first person written, the journal entry of the whole company is too, and it cannot be exported together with the others.",
            "Use the currency of the pay group (or of the earlier entries) when the calculation names none (LiabilityService).",
            "R-2146",
            f => f.Figure.Contains("currency", StringComparison.Ordinal)),
        new("D3", "On 31 December the money set aside for leave falls to nothing for one month",
            "The leave year end takes the carried days out on 31 December and puts them in on 1 January; the amount set aside reads the entries up to 31 December, so the carried days are missing for that one day and come back in January.",
            "Count carried days that enter on the next day as still owed on the last day of the leave year (LeaveLiabilityCalculator).",
            "R-2147",
            f => f.Figure.StartsWith("set aside for leave", StringComparison.Ordinal) && f.Month == YearScript.Day(2031, 12, 1)),
        new("D4", "Money set aside for a leaver is never released after the final settlement (risk R-468)",
            "The final settlement pays the gratuity and the leave, but the amounts set aside for them month by month stay in the books for good: the monthly calculation leaves out people who are no longer employed, and the settlement writes no closing entry. The cost stands in the journal twice.",
            "Write the closing movement when the settlement's run is locked, or let the monthly calculation bring everybody who left since the last one to nothing (LiabilityService.AccruePeriodAsync).",
            "R-2145",
            f => f.Figure.StartsWith("set aside for", StringComparison.Ordinal) && f.Person.StartsWith("LEAVER", StringComparison.Ordinal)),
        new("D5", "The tax certificate counts a separately taxed bonus and its tax twice",
            "The year-to-date figures on a payslip already include payments taxed at a rate of their own; the certificate adds them again, so it shows more taxed income and more tax than the payslips.",
            "Take the separately taxed income and tax out of the slab figures instead of adding them to the total (ReturnRules.Figures).",
            "R-2144",
            f => f.Figure.StartsWith("tax certificate", StringComparison.Ordinal) && f.Person == "BONUS"),
        new("D6", "Somebody who changes department keeps being charged to the old one",
            "The cost split written at the hire (everything to the department of that day) is carried on when a person moves, so the payroll journal books their pay to the old department in every later month. The journal's totals are right; only the department is wrong.",
            "When a move names no split and the split so far is the one made at the hire, let it follow the new department from that date (EmploymentService; asked of the coordinator on pull request #397).",
            null,
            f => f.Figure.StartsWith("journal by department", StringComparison.Ordinal)),
        new("D7", "The leave of somebody who moves to another company is moved before the last month's leave is worked out",
            "The move takes the leave along at 20 past midnight on the first day in the new company. At half past one the same night the old company adds the last month's leave and corrects the yearly days to the months worked there: both stay behind. The person loses a day and a half of annual leave and gets 8.33 days of casual leave too many.",
            "Work out what is due up to the last day before the leave is moved, as the final settlement does before it pays leave out (LeaveTransfers.PostDueAsync; ruled in R-2378, a slice of its own corrects it).",
            null,
            f => f.Invariant == "4" && f.Person.StartsWith(YearScript.Mover, StringComparison.Ordinal)),
        new("D8", "Money set aside for somebody who moves to another company stays in the old company's books for good",
            "The new company sets the whole gratuity and the leave aside from the first month on, because the service goes on there. The old company leaves the person out of its monthly calculation from the last day on and writes no closing entry: the cost stands in the journals of both companies.",
            "Write the closing movement when the person's move is in force, as the final settlement does since R-2145 (LiabilityRows; ruled in R-2379, a slice of its own corrects it).",
            null,
            f => f.Invariant == "6" && f.Person == YearScript.Mover && f.Figure.StartsWith("set aside for", StringComparison.Ordinal)),
    ];
}
