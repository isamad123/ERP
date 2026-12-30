using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>One figure that is not what it must be: the invariant, the month, whose figure, which figure, what it must be and what is stored.</summary>
internal sealed record Finding(string Invariant, DateOnly Month, string Person, string Figure, string Expected, string Actual)
{
    public override string ToString() => $"{Invariant} | {YearScript.Name(Month)} | {Person} | {Figure} | expected {Expected} | stored {Actual}";
}

/// <summary>An invariant after one month: how many figures it compared, which of them differ, and the main figure of the month for the report.</summary>
internal sealed class MonthCheck(string id, DateOnly month)
{
    public string Id { get; } = id;

    public DateOnly Month { get; } = month;

    public int Compared { get; private set; }

    public List<Finding> Findings { get; } = [];

    /// <summary>Every figure looked at, right or wrong: a corrected defect counts as gone only when its figures were looked at.</summary>
    public HashSet<(string Person, string Figure)> Looked { get; } = [];

    /// <summary>The month's main figures in words, for the report ("net pay 1,234.00").</summary>
    public List<string> Figures { get; } = [];

    /// <summary>The month's tie-out table (check 11 only).</summary>
    public List<TieOutRow> TieOut { get; } = [];

    /// <summary>The same check of the second company, taken into this one: its people and its figures carry the company's name (R-2371).</summary>
    public void TakeIn(MonthCheck second)
    {
        ArgumentNullException.ThrowIfNull(second);
        static string Named(string person) => person + Second;
        Compared += second.Compared;
        Findings.AddRange(second.Findings.Select(f => f with { Person = Named(f.Person) }));
        Looked.UnionWith(second.Looked.Select(l => (Named(l.Person), l.Figure)));
        Figures.AddRange(second.Figures.Select(x => "second company: " + x));
        SecondTieOut.AddRange(second.TieOut);
    }

    /// <summary>What stands after the name of everybody and everything of the second company.</summary>
    public const string Second = " (second company)";

    public List<TieOutRow> SecondTieOut { get; } = [];

    public static string Text(decimal v) => v.ToString("#,##0.00##", CultureInfo.InvariantCulture);

    /// <summary>Compares two amounts exactly, to the last stored place.</summary>
    public void Same(string person, string figure, decimal expected, decimal actual)
    {
        Compared++;
        Looked.Add((person, figure));
        if (expected != actual)
        {
            Findings.Add(new Finding(Id, Month, person, figure, Text(expected), Text(actual)));
        }
    }

    public void Same(string person, string figure, string expected, string actual)
    {
        Compared++;
        Looked.Add((person, figure));
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            Findings.Add(new Finding(Id, Month, person, figure, expected, actual));
        }
    }

    /// <summary>Compares two sets of amounts by name: one that is missing on either side is a difference (its other side is zero).</summary>
    public void SameAll<T>(IReadOnlyDictionary<T, decimal> expected, IReadOnlyDictionary<T, decimal> actual, Func<T, (string Person, string Figure)> name)
        where T : notnull
    {
        foreach (var key in expected.Keys.Union(actual.Keys).OrderBy(k => name(k).Person, StringComparer.Ordinal).ThenBy(k => name(k).Figure, StringComparer.Ordinal))
        {
            var (person, figure) = name(key);
            Same(person, figure, expected.GetValueOrDefault(key), actual.GetValueOrDefault(key));
        }
    }
}

/// <summary>What the pure engine makes of a stored snapshot (invariant 1b only; the product's own code, never used by another invariant).</summary>
internal sealed record WorkedAgain(bool SnapshotIntact, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableToDate, decimal TaxToDate, IReadOnlyList<StoredLine> Lines);

/// <summary>
/// The invariants of slice S1.83 (CR-202 part 1), asked after every month. They read only the stored rows (<see cref="YearFacts"/>), the files the bank and the bookkeeper would get,
/// and the independent book (<see cref="YearBook"/>). Each says how many figures it compared; one that compared nothing in a month where the script expects something is itself a finding (R-2113).
/// What each can and cannot catch is written in the slice file and printed in the report (<see cref="All"/>).
/// </summary>
internal sealed partial class YearInvariants(YearScript script, YearBook book, Func<StoredResult, WorkedAgain> engine)
{
    /// <summary>An invariant in plain words for the report: the question, where the expected figure comes from, and what the check can and cannot catch.</summary>
    internal sealed record About(string Id, string Question, string Oracle, string Catches, string Misses);

    public static IReadOnlyList<About> All { get; } =
    [
        new("1a", "Do the lines of every payslip add up to its totals, and the payslips to the totals of the run?", "Plain addition of the stored lines", "A total or line that was changed, lost or doubled", "A wrong line that is also in the total"),
        new("1b", "Does the stored working paper of every payslip, calculated again, give the stored payslip?", "The product's own calculation engine: not independent", "A payslip that does not belong to its working paper, or was changed later", "A wrong formula in the engine (1c does that)"),
        new("1c", "Is every amount on every payslip what a person with the rule sheet would write?", "The independent book: own arithmetic, no product code", "Wrong part-month pay, arrears paid twice or never, a missed input, a wrong formula", "A rule the script does not use"),
        new("2", "Was everybody paid exactly once and exactly their net, into their own account, and does the bank file say the same?", "The stored nets, the book's list of held, released and reversed salaries and of everybody's accounts, and the bank file read as text", "Somebody unpaid, paid twice, paid a wrong amount, or paid into another account", "What the bank does with the file"),
        new("3", "Do loans agree: owed plus repaid is what was lent, and every installment is the scheduled one?", "The loan ledger added up, and the book's own schedule", "An installment skipped or doubled, wrong interest, schedule and ledger apart", "An interest rule both the script and the book misread"),
        new("4", "Do the entries of annual and casual leave give the right balance, and does carried leave expire when it should?", "The book's own list of entries, one by one", "Wrong earning, carry-forward, pay-out, expiry or usage", "Leave rules the script does not use; the entries of unpaid leave (their effect on the pay is checked)"),
        new("5", "Is the tax right each month and over the whole year, and does the certificate say the same as the payslips?", "The book's own tax calculation over the TEST table, and plain addition", "Wrong projection, year-end settlement, bonus tax or certificate", "Whether any real law is right: the numbers are invented"),
        new("6", "Do contributions, the fund's accounts, the company fund and the money set aside for leavers agree?", "The book's rate times base, and the fund ledger added up", "A contribution not posted or posted twice, a wrong profit share, a wrong amount set aside", "Real contribution rates: the numbers are invented"),
        new("7", "Does the journal of the month equal the payslips, component by component and department by department, does each claim stand in it once, and does the exported file balance?", "The stored payslip lines added up, the book's departments and claims, and the exported file read as text", "A component or claim missing or doubled, a cost in the wrong department, a reopened run posted twice, a file that differs from what was recorded", "The accounts the customer chooses"),
        new("8", "Has anything changed that was final: payslips, attendance, ledgers, payments, journals, certificates?", "A fingerprint (SHA-256) of every final row, taken when it became final", "Any later change or removal, by any path", "A change made before the first fingerprint; something added later (for that the closed months are asked again at the end)"),
        new("10", "Do travel advances, the company's card and medical claims agree: what was paid out, used and given back, what each claim still paid, and is no medical claim above its yearly limit?", "The independent book, from the trips, card purchases and medical bills of the script", "An advance forgotten or used twice, a card purchase paid to the person as well, a medical claim paid twice or beyond the limit, an entry missing in the journal", "What the card issuer or the bank does"),
        new("11", "Do payslips, journal, bank files and ledgers say the same about the same money (the tie-out table)?", "The stored figures only, one against the other", "One of the books apart from the others", "A wrong figure that stands in all of them (the other checks do that)"),
        new("9", "Does the same start give the same results, to the last figure?", "Two whole years run separately and compared", "Something that depends on the hour, the order or chance", "A mistake both runs make"),
    ];

    private readonly Dictionary<(string What, Guid Id), FinalRow> _final = [];

    /// <summary>All invariants after a month. <paramref name="remember"/>: the final rows seen now are the fingerprints the next months are held against (a proof does not remember).</summary>
    public IReadOnlyList<MonthCheck> After(DateOnly month, YearFacts f, YearFiles files, bool remember = true)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(files);
        List<MonthCheck> checks =
        [
            Run("1a", month, c => Additions(c, f)), Run("1b", month, c => Snapshots(c, f)), Run("1c", month, c => Payslips(c, f)), Run("2", month, c => Payments(c, f, files, month)), Run("3", month, c => Loans(c, f)),
            Run("4", month, c => Leave(c, f)), Run("5", month, c => Tax(c, f)), Run("6", month, c => Contributions(c, f)), Run("7", month, c => Journal(c, f, files)), Run("8", month, c => Final(c, f, remember)),
            Run("10", month, c => TripsAndCards(c, f)), Run("11", month, c => TieOut(c, f, files)),
        ];
        return [.. checks.Where(c => Asks(c.Id))];
    }

    /// <summary>The checks that are asked again for every closed month at the end: all but 3, which reads what a loan owes today, and 8, which looks at every month each time.</summary>
    public static IReadOnlyList<string> AskedAgain { get; } = ["1a", "1b", "1c", "2", "4", "5", "6", "7", "10", "11"];

    /// <summary>
    /// The closed months once more with the rows as they are after the last month: what somebody added to a month after it was finished (a second payment, another line, a second journal
    /// entry) is found only so (review of S1.83, R-2241). The only thing that may differ from the month's own day is what the book says is paid later (<see cref="YearBook.PaidIn"/>).
    /// </summary>
    public IReadOnlyList<MonthCheck> Again(YearFacts f, YearFiles files)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(files);
        return
        [
            .. script.Months.SkipLast(1).SelectMany(month => new[] // the checks the script has a story for
            {
                Run("1a", month, c => Additions(c, f)), Run("1b", month, c => Snapshots(c, f)), Run("1c", month, c => Payslips(c, f)), Run("2", month, c => Payments(c, f, files, script.Months[^1])),
                Run("4", month, c => Leave(c, f)), Run("5", month, c => Tax(c, f)), Run("6", month, c => Contributions(c, f)), Run("7", month, c => Journal(c, f, files)),
                Run("10", month, c => TripsAndCards(c, f)), Run("11", month, c => TieOut(c, f, files)),
            }).Where(c => Asks(c.Id)),
        ];
    }

    private MonthCheck Run(string id, DateOnly month, Action<MonthCheck> body)
    {
        var check = new MonthCheck(id, month);
        body(check);
        var firstFingerprints = id == "8" && month == script.Months[0]; // nothing was final before the first month
        if (check.Compared == 0 && !firstFingerprints)
        {
            check.Findings.Add(new Finding(id, month, "the company", "figures compared", "some", "none"));
        }

        return check;
    }

    private static string RunOf(string run) => run == Runs.Regular ? string.Empty : run + ": ";

    private static bool In(DateOnly day, DateOnly month) => day >= month && day <= YearScript.MonthEnd(month);

    // ------------------------------------------------------------------ 1: payslips

    /// <summary>1a: gross is the earnings, employer cost the employer's shares, net is gross and reimbursements less deductions; and the run's totals are its payslips added up.</summary>
    private static void Additions(MonthCheck c, YearFacts f)
    {
        var results = f.Results.Where(r => r.Month == c.Month).ToList();
        foreach (var r in results)
        {
            decimal Sum(string kind) => r.Lines.Where(l => l.Kind == kind).Sum(l => l.Amount);
            c.Same(r.Person, RunOf(r.Run) + "gross pay (sum of the earnings)", Sum("earning"), r.Gross);
            c.Same(r.Person, RunOf(r.Run) + "deductions (sum of the deductions)", Sum("deduction"), r.Deductions);
            c.Same(r.Person, RunOf(r.Run) + "employer's cost (sum of the employer's shares)", Sum("employer_contribution"), r.EmployerCost);
            c.Same(r.Person, RunOf(r.Run) + "net pay (earnings and reimbursements less deductions)", Sum("earning") + Sum("reimbursement") - Sum("deduction"), r.Net);
        }

        foreach (var run in f.Runs.Where(r => r.Month == c.Month && r.Status is "locked" or "paid" or "posted" or "closed"))
        {
            var mine = results.Where(r => r.RunId == run.Id).ToList();
            c.Same("the company", $"{run.Run} run: total gross", mine.Sum(r => r.Gross), run.Gross);
            c.Same("the company", $"{run.Run} run: total net", mine.Sum(r => r.Net), run.Net);
            c.Same("the company", $"{run.Run} run: total employer's cost", mine.Sum(r => r.EmployerCost), run.Employer);
            c.Same("the company", $"{run.Run} run: number of payslips", mine.Count, run.People);
        }

        c.Figures.Add($"{results.Count} payslips, gross {MonthCheck.Text(results.Where(r => !r.Reversed).Sum(r => r.Gross))}, net {MonthCheck.Text(results.Where(r => !r.Reversed).Sum(r => r.Net))}");
    }

    /// <summary>1b: the stored snapshot through the pure engine again (CR-202); the fingerprint kept beside the snapshot is its own.</summary>
    private void Snapshots(MonthCheck c, YearFacts f)
    {
        foreach (var r in f.Results.Where(r => r.Month == c.Month))
        {
            var again = engine(r);
            c.Same(r.Person, RunOf(r.Run) + "fingerprint of the working paper", "intact", again.SnapshotIntact ? "intact" : "does not match");
            c.Same(r.Person, RunOf(r.Run) + "gross pay", again.Gross, r.Gross);
            c.Same(r.Person, RunOf(r.Run) + "deductions", again.Deductions, r.Deductions);
            c.Same(r.Person, RunOf(r.Run) + "net pay", again.Net, r.Net);
            c.Same(r.Person, RunOf(r.Run) + "employer's cost", again.EmployerCost, r.EmployerCost);
            c.Same(r.Person, RunOf(r.Run) + "taxed income of the year to date", again.TaxableToDate, r.TaxableToDate);
            c.Same(r.Person, RunOf(r.Run) + "tax of the year to date", again.TaxToDate, r.TaxToDate);
            c.SameAll(ByLine(again.Lines), ByLine(r.Lines), k => (r.Person, RunOf(r.Run) + k));
        }
    }

    private static Dictionary<LineKey, decimal> ByLine(IEnumerable<StoredLine> lines) =>
        lines.GroupBy(l => new LineKey(l.Part, l.For)).Select(g => (g.Key, Amount: g.Sum(l => l.Amount))).Where(g => g.Amount != 0m).ToDictionary(g => g.Key, g => g.Amount);

    /// <summary>1c: every line of every payslip against the book, and nobody has a payslip the book does not know.</summary>
    private void Payslips(MonthCheck c, YearFacts f)
    {
        static string Name((string Person, string Run, bool Reversed) k) => (k.Run == Runs.Regular ? "payslip" : k.Run + " payslip") + (k.Reversed ? " (reversed)" : string.Empty);
        var expected = book.Slips.Where(s => s.Month == c.Month).ToDictionary(s => (s.Person, s.Run, s.Reversed));
        var stored = f.Results.Where(r => r.Month == c.Month).GroupBy(r => (r.Person, r.Run, r.Reversed)).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var key in expected.Keys.Union(stored.Keys).OrderBy(k => k.Person, StringComparer.Ordinal).ThenBy(k => k.Run, StringComparer.Ordinal))
        {
            var have = stored.GetValueOrDefault(key) ?? [];
            var want = expected.GetValueOrDefault(key);
            c.Same(key.Person, Name(key) + ": number", want is null ? 0 : 1, have.Count);
            if (want is null || have.Count != 1)
            {
                continue;
            }

            var r = have[0];
            var prefix = key.Reversed ? "reversed payslip: " : RunOf(key.Run);
            c.SameAll(want.Lines, ByLine(r.Lines), k => (key.Person, prefix + k));
            c.Same(key.Person, prefix + "gross pay", want.Gross, r.Gross);
            c.Same(key.Person, prefix + "deductions", want.Deductions, r.Deductions);
            c.Same(key.Person, prefix + "net pay", want.Net, r.Net);
            c.Same(key.Person, prefix + "employer's cost", want.EmployerCost, r.EmployerCost);
        }

        // The exchange rate the month's payroll stands on; one that was entered wrong first stays in the list as replaced.
        if (script.People.Any(p => p.Abroad))
        {
            var rates = f.PartTwo.Rates.Where(r => r.Month == c.Month).ToList();
            var inForce = rates.Where(r => !r.Replaced).ToList();
            c.Same("the company", "exchange rates in force", 1, inForce.Count);
            c.Same("the company", "exchange rate in force", YearScript.RateOf(c.Month), inForce.Sum(r => r.Rate));
            c.Same("the company", "exchange rates replaced", c.Month == YearScript.RateCorrectedIn ? 1 : 0, rates.Count - inForce.Count);
        }

        c.Figures.Add($"net by the book {MonthCheck.Text(expected.Values.Where(s => !s.Reversed).Sum(s => s.Net))}");
    }

    // ------------------------------------------------------------------ 2: payments

    /// <summary>2, as it stands when the month <paramref name="now"/> is done: a salary held and paid later is not paid yet in its own month, and is paid in full when asked later.</summary>
    private void Payments(MonthCheck c, YearFacts f, YearFiles files, DateOnly now)
    {
        var expected = book.Payments.Where(p => p.PaidIn == c.Month).ToDictionary(p => (p.Person, p.PaidByRun, p.ResultMonth, p.ResultRun), p => p.Amount);
        var lines = f.Payments.Where(p => p.PaidIn == c.Month).ToList();
        var paid = lines.GroupBy(p => (p.Person, p.PaidByRun, p.ResultMonth, p.ResultRun)).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        c.SameAll(expected, paid, k => (k.Person, $"paid by the {k.PaidByRun} run" + (k.ResultMonth == c.Month ? string.Empty : $" for {YearScript.Name(k.ResultMonth)}")));

        // Stored figures only: whatever is final by now and neither reversed nor held is paid in full, not less and not more, over all payments ever made for it.
        var total = f.Payments.GroupBy(p => (p.Person, p.ResultMonth, p.ResultRun)).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        foreach (var r in f.Results.Where(r => r.Month == c.Month))
        {
            var paidByNow = book.PaidIn(r.Person, r.Month, r.Run, r.Reversed) <= now;
            c.Same(r.Person, RunOf(r.Run) + (r.Reversed ? "paid for a reversed payslip" : paidByNow ? "all payments for the payslip" : "paid for a held payslip"), paidByNow ? r.Net : 0m,
                total.GetValueOrDefault((r.Person, r.Month, r.Run)));
        }

        foreach (var line in lines.Where(l => l.Status != "paid"))
        {
            c.Same(line.Person, "status of the payment " + line.Reference, "paid", line.Status);
        }

        // Into whose account: the bank's files line by line and the cash lines, against the accounts the book knows. An account that is nobody's is named by its number.
        var accounts = script.People.SelectMany(p => script.AccountsOf(p.Key).Where(a => a.Where != YearScript.Cash).Select(a => (a.Where, p.Key))).ToDictionary(a => a.Where, a => a.Key, StringComparer.Ordinal);
        var sent = f.Batches.Where(b => b.Month == c.Month && b.Mode == "bank_transfer").SelectMany(b => files.BankLines(b.Id).Select(l => (b.Run, Person: accounts.GetValueOrDefault(l.Iban, "(nobody)"), Where: l.Iban, l.Amount)))
            .Concat(lines.Where(l => l.Mode == YearScript.Cash).Select(l => (Run: l.PaidByRun, l.Person, Where: YearScript.Cash, l.Amount)));
        c.SameAll(book.TransfersOf(c.Month).GroupBy(t => (t.PaidByRun, t.Person, t.Where)).ToDictionary(g => g.Key, g => g.Sum(t => t.Amount)),
            sent.GroupBy(l => (l.Run, l.Person, l.Where)).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount)),
            k => (k.Item2, $"sent by the {k.Item1} run " + (k.Item3 == YearScript.Cash ? "in cash" : "into account " + k.Item3)));

        // Each batch: its written total and count, and for a bank transfer the file as the bank reads it.
        foreach (var batch in f.Batches.Where(b => b.Month == c.Month))
        {
            var mine = lines.Where(l => l.Batch == batch.Id).ToList();
            c.Same("the company", $"total written on batch {batch.Mode} of the {batch.Run} run", mine.Sum(l => l.Amount), batch.Total);
            c.Same("the company", $"lines written on batch {batch.Mode} of the {batch.Run} run", mine.Count, batch.Lines);
            if (batch.Mode != "bank_transfer")
            {
                continue;
            }

            c.Same("the company", $"account the {batch.Run} run is paid from", "the company's own account", batch.PaidFrom);

            var file = files.Bank.GetValueOrDefault(batch.Id, string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var inFile = files.BankLines(batch.Id).GroupBy(l => l.Reference, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount), StringComparer.Ordinal);
            foreach (var line in mine)
            {
                c.Same(line.Person, $"amount in the bank file of the {batch.Run} run", line.Amount, inFile.GetValueOrDefault(line.Reference));
            }

            c.Same("the company", $"lines in the bank file of the {batch.Run} run", mine.Count, files.BankLines(batch.Id).Count);
            c.Same("the company", $"total at the top of the bank file of the {batch.Run} run", mine.Sum(l => l.Amount), file.Length > 0 ? decimal.Parse(file[0][^12..], CultureInfo.InvariantCulture) / 100m : 0m);
        }

        c.Figures.Add($"{lines.Count} payments, {MonthCheck.Text(lines.Sum(l => l.Amount))}");
    }

    // ------------------------------------------------------------------ 3: loans

    private void Loans(MonthCheck c, YearFacts f)
    {
        var day = YearScript.PayrollOn(c.Month);
        decimal owedByAll = 0m;
        foreach (var s in script.People.Where(p => p.Loan is not null))
        {
            var loan = f.Loans.SingleOrDefault(l => l.Person == s.Key);
            var expected = s.Loan!.AskedOn < day ? s.Loan.Principal : 0m;
            c.Same(s.Key, "amount lent", expected, loan?.Principal ?? 0m);
            if (loan is null || expected == 0m)
            {
                continue;
            }

            // The ledger: disbursements add, recoveries take away; it never falls below zero; what is owed is the book's figure.
            decimal owed = 0m, repaid = 0m;
            foreach (var entry in f.LoanEntries.Where(e => e.Person == s.Key))
            {
                owed += entry.Amount;
                repaid -= Math.Min(0m, entry.Amount);
                if (owed < 0m)
                {
                    c.Same(s.Key, $"loan balance after the {entry.Kind} of {entry.On:yyyy-MM-dd}", "not below zero", MonthCheck.Text(owed));
                }
            }

            var paidOut = f.LoanEntries.Where(e => e.Person == s.Key && e.Amount > 0m).Sum(e => e.Amount);
            c.Same(s.Key, "loan paid out", loan.Principal, paidOut);
            c.Same(s.Key, "owed plus repaid", loan.Principal, owed + repaid);
            c.Same(s.Key, "still owed on the loan", book.OwedAfter(s.Key, c.Month), owed);
            owedByAll += owed;

            // The rest of a loan that moves with its person leaves one company and enters the other on the day of the move, once.
            c.Same(s.Key, "rest of the loan that moved with the person", book.OffsetsOf(c.Month).Concat(book.OffsetsOf(c.Month.AddMonths(1)).Where(o => o.On <= day)).Where(o => o.Person == s.Key && o.Key is Offsets.LoanIn or Offsets.LoanOut).Sum(o => o.Amount),
                f.LoanEntries.Where(e => e.Person == s.Key && e.Kind is Offsets.LoanIn or Offsets.LoanOut && e.On >= c.Month && e.On <= day).Sum(e => Math.Abs(e.Amount)));

            // What the loan's record says: a loan that has moved with its person is no longer one of this company.
            c.Same(s.Key, "state of the loan", s.Leaves is { ToSecondCompany: true } gone && gone.LastDay <= YearScript.MonthEnd(c.Month) ? "transferred" : book.OwedAfter(s.Key, c.Month) == 0m ? "settled" : "active", loan.Status);

            // The schedule: the installments this month's payroll took are the book's, and those still open are what the ledger says is owed.
            var taken = f.Installments.Where(i => i.Person == s.Key && i.TakenIn == c.Month).ToList();
            var planned = book.Loans[s.Key].Where(i => i.Month == c.Month).ToList();
            c.Same(s.Key, "principal taken by this month's payroll", planned.Sum(i => i.Principal), taken.Sum(i => i.Principal));
            c.Same(s.Key, "interest taken by this month's payroll", planned.Sum(i => i.Interest), taken.Sum(i => i.Interest));
            c.Same(s.Key, "loan deduction on the payslip", taken.Sum(i => i.Principal + i.Interest), f.Results.Where(r => r.Person == s.Key && r.Month == c.Month && !r.Reversed).SelectMany(r => r.Lines).Where(l => l.Part == Parts.Loan).Sum(l => l.Amount));
            var open = f.Installments.Where(i => i.Person == s.Key && i.TakenIn is null && i.Status is "scheduled" or "held").Sum(i => i.Principal);
            c.Same(s.Key, "principal of the installments still to come", owed, open);
        }

        c.Figures.Add($"still owed by all {MonthCheck.Text(owedByAll)}");
    }

    // ------------------------------------------------------------------ 4: leave

    private void Leave(MonthCheck c, YearFacts f)
    {
        var end = YearScript.MonthEnd(c.Month);
        static (string, string, int, DateOnly, string) Key(string person, string type, int year, DateOnly on, string kind) => (person, type, year, on, kind);
        var expected = book.Leave.Where(e => In(e.On, c.Month)).GroupBy(e => Key(e.Person, e.Type, e.Year, e.On, e.Kind)).ToDictionary(g => g.Key, g => g.Sum(e => e.Quantity));
        var mine = f.Leave.Where(e => e.Type != "LWP" && e.Person != YearFacts.Manager).ToList();
        var stored = mine.Where(e => In(e.On, c.Month)).GroupBy(e => Key(e.Person, e.Type, e.Year, e.On, e.Kind)).ToDictionary(g => g.Key, g => g.Sum(e => e.Quantity));
        c.SameAll(expected, stored, k => (k.Item1, $"{k.Item2} leave {k.Item3}: {k.Item5} of {k.Item4:yyyy-MM-dd}"));

        // The closing balance of each type and leave year: every entry ever made up to the month's end.
        var closing = mine.Where(e => e.On <= end).GroupBy(e => (e.Person, e.Type, e.Year)).ToDictionary(g => g.Key, g => g.Sum(e => e.Quantity));
        c.SameAll(book.Leave.Where(e => e.On <= end).GroupBy(e => (e.Person, e.Type, e.Year)).ToDictionary(g => g.Key, g => g.Sum(e => e.Quantity)), closing, k => (k.Person, $"{k.Type} leave {k.Year}: balance at the month's end"));

        // Carried leave keeps its date of expiry.
        foreach (var carried in book.Leave.Where(e => e.Expires is not null && In(e.On, c.Month)))
        {
            var have = f.Leave.Where(e => e.Person == carried.Person && e.Type == carried.Type && e.On == carried.On && e.Kind == carried.Kind && e.Quantity > 0m && e.Quantity == carried.Quantity).ToList();
            c.Same(carried.Person, $"{carried.Type} leave carried into {carried.Year}: last day to use it", $"{carried.Expires:yyyy-MM-dd}", have.Count == 1 ? $"{have[0].Expires:yyyy-MM-dd}" : "no single entry");
        }

        c.Figures.Add($"annual leave of all {MonthCheck.Text(closing.Where(b => b.Key.Type == "ANNUAL").Sum(b => b.Value))} days");
    }

    // ------------------------------------------------------------------ 5: tax

    private void Tax(MonthCheck c, YearFacts f)
    {
        var year = YearScript.TaxYear(c.Month);
        var ofYear = f.Results.Where(r => r.TaxYear == year && !r.Reversed && r.Month <= c.Month).ToList();
        var bookYear = book.Slips.Where(s => YearScript.TaxYear(s.Month) == year && !s.Reversed && s.Month <= c.Month).ToList();
        foreach (var s in script.People)
        {
            var mine = ofYear.Where(r => r.Person == s.Key).ToList();
            var want = bookYear.Where(x => x.Person == s.Key).ToList();
            if (mine.Count == 0 && want.Count == 0)
            {
                continue;
            }

            static decimal TaxLines(StoredResult r) => r.Lines.Where(l => l.Part == Parts.Tax).Sum(l => l.Amount);
            c.Same(s.Key, "tax of the month", want.Where(x => x.Month == c.Month).Sum(x => x.Of(Parts.Tax)), mine.Where(r => r.Month == c.Month).Sum(TaxLines));
            c.Same(s.Key, "tax of the year so far", want.Sum(x => x.Of(Parts.Tax)), mine.Sum(TaxLines));

            // What the last full payslip of the month says about the year with this company is what its payslips add up to, at whatever rate.
            if (mine.LastOrDefault(r => r.Month == c.Month && (r.Run is Runs.Regular or Runs.Settlement or Runs.Correction)) is { } last)
            {
                c.Same(s.Key, "year-to-date tax written on the payslip", mine.Sum(TaxLines), last.TaxToDate);
                c.Same(s.Key, "year-to-date taxed income written on the payslip", want.Sum(x => x.Taxable), last.TaxableToDate);
            }

            // The year is done (June, or the month the person leaves): what was taken is the tax of what was earned, to the rounding of one whole unit a month.
            if (c.Month.Month == 6 || (s.Leaves is { } gone && In(gone.LastDay, c.Month)))
            {
                var before = s.Before is { } b && YearScript.TaxYear(s.Joined) == year ? b : new EarlierEmployer(0m, 0m);
                var earned = want.Where(x => x.Run != Runs.Bonus).Sum(x => x.Taxable) + before.Income;
                var due = YearBook.YearTax(earned, year);
                var taken = mine.Sum(r => TaxLines(r) - r.SeparateTax) + before.Tax;
                c.Same(s.Key, "tax of the whole year", Math.Round(due, 0, MidpointRounding.AwayFromZero), taken);
            }

            if (c.Month.Month == 6)
            {
                Certificate(c, f, s, mine, year);
            }
        }

        c.Figures.Add($"tax of the month {MonthCheck.Text(ofYear.Where(r => r.Month == c.Month).SelectMany(r => r.Lines).Where(l => l.Part == Parts.Tax).Sum(l => l.Amount))}");
    }

    /// <summary>The certificate of the closed year is the final version and says what the person's payslips add up to; the one made before the year was closed stays beside it, marked provisional.</summary>
    private void Certificate(MonthCheck c, YearFacts f, Story s, List<StoredResult> payslips, int year)
    {
        var versions = f.Certificates.Where(x => x.Person == s.Key && x.TaxYear == year).OrderBy(x => x.Version).ToList();
        var last = versions.LastOrDefault();
        c.Same(s.Key, $"tax certificate {year}", "final", last is null ? "none" : last.Provisional ? "provisional" : "final");
        c.Same(s.Key, $"tax certificate {year}: versions kept", "1 provisional, 2 final", string.Join(", ", versions.Select(v => $"{v.Version} {(v.Provisional ? "provisional" : "final")}")));
        if (last is null)
        {
            return;
        }

        decimal Of(string figure) => last.Figures.GetValueOrDefault(figure);
        var counted = payslips.Where(r => r.Run != Runs.Release).ToList(); // a released salary was already on the payslip it was held from
        var before = s.Before is { } b && YearScript.TaxYear(s.Joined) == year ? b : new EarlierEmployer(0m, 0m);
        var separateTax = counted.Sum(r => r.SeparateTax);
        var (income, tax) = book.Certificate(s.Key, year);
        c.Same(s.Key, $"tax certificate {year}: gross pay", counted.Sum(r => r.Gross), Of("gross"));
        var early = counted.SelectMany(r => r.Lines).Where(l => l.Part == Parts.EarlyTaken).Sum(l => l.Amount); // salary received early is pay of the year, not a deduction of it (R-2105)
        c.Same(s.Key, $"tax certificate {year}: deductions", counted.Sum(r => r.Deductions) - early, Of("deductions"));
        c.Same(s.Key, $"tax certificate {year}: net pay", counted.Sum(r => r.Net), Of("net"));
        c.Same(s.Key, $"tax certificate {year}: tax deducted", tax, Of("taxDeducted"));
        c.Same(s.Key, $"tax certificate {year}: tax at a rate of its own", separateTax, Of("separateTax"));
        c.Same(s.Key, $"tax certificate {year}: taxed income", income, Of("taxableIncome"));
        c.Same(s.Key, $"tax certificate {year}: income of the earlier employer", before.Income, Of("previousEmployerTaxableIncome"));
        c.Same(s.Key, $"tax certificate {year}: tax of the earlier employer", before.Tax, Of("previousEmployerTaxDeducted"));
    }

    // ------------------------------------------------------------------ 6: contributions, funds, liabilities

    private void Contributions(MonthCheck c, YearFacts f)
    {
        var results = f.Results.Where(r => r.Month == c.Month && !r.Reversed).ToList();
        foreach (var s in script.People.Where(p => p.Contributes))
        {
            var lines = results.Where(r => r.Person == s.Key).SelectMany(r => r.Lines).ToList();
            decimal Line(string part) => lines.Where(l => l.Part == part).Sum(l => l.Amount);
            var slip = book.Slips.Where(x => x.Person == s.Key && x.Month == c.Month && !x.Reversed).ToList();
            if (slip.Count > 0)
            {
                foreach (var (part, name) in new[] { (Parts.FundEmployee, "fund, own share"), (Parts.FundEmployer, "fund, company's share"), (Parts.SocialEmployee, "social, own share"), (Parts.SocialEmployer, "social, company's share") })
                {
                    c.Same(s.Key, "contribution on the payslip: " + name, slip.Sum(x => x.Of(part)), Line(part));
                }
            }

            // The fund's account: this month's postings are the payslip's shares, and its balance is every posting up to the month's end.
            var account = f.Fund.Where(e => e.Person == s.Key).ToList();
            decimal Posted(string kind) => account.Where(e => e.Kind == kind && In(e.On, c.Month)).Sum(e => e.Amount);
            c.Same(s.Key, "fund account: own share posted", Line(Parts.FundEmployee), Posted("employee_contribution"));
            c.Same(s.Key, "fund account: company's share posted", Line(Parts.FundEmployer), Posted("employer_contribution"));
            foreach (var (kind, name) in new[] { ("withdrawal", "withdrawn"), ("profit", "profit of the year"), ("transfer_out", "gone along to the second company"), ("transfer_in", "come from the first company") })
            {
                var wanted = book.Fund.Where(e => e.Person == s.Key && e.Kind == kind && e.Month == c.Month).Sum(e => e.Amount);
                var have = account.Where(e => In(e.On, c.Month) && e.Kind == kind).Sum(e => e.Amount);
                if (wanted != 0m || have != 0m)
                {
                    c.Same(s.Key, "fund account: " + name, wanted, have);
                }
            }

            c.Same(s.Key, "fund account: balance", book.Fund.Where(e => e.Person == s.Key && e.Month <= c.Month).Sum(e => e.Amount), account.Where(e => e.On <= YearScript.MonthEnd(c.Month)).Sum(e => e.Amount));
        }

        // What the company sets aside for the day people leave: gratuity and leave that would be paid out, on the month's last day.
        foreach (var kind in new[] { "gratuity", "leave_encashment" })
        {
            var name = kind == "gratuity" ? "set aside for gratuity" : "set aside for leave to be paid out";
            var latest = f.Accruals.Where(a => a.Kind == kind && a.Month <= c.Month).GroupBy(a => a.Person).ToDictionary(g => g.Key, g => g.OrderBy(a => a.Month).ThenBy(a => a.Seq).ToList());
            foreach (var s in script.People.Where(p => p.Joined <= YearScript.MonthEnd(c.Month)))
            {
                var mine = latest.GetValueOrDefault(s.Key) ?? [];
                c.Same(s.Key, name, book.SetAside(s.Key, kind, c.Month), mine.Count == 0 ? 0m : mine[^1].Balance);
                c.Same(s.Key, name + ": movements added up", mine.Count == 0 ? 0m : mine[^1].Balance, mine.Sum(a => a.Movement));
                if (s.Abroad)
                {
                    c.Same(s.Key, name + ": rows written although the wage is unknown", 0, mine.Count); // unknown is not nothing (R-2183)
                }

                foreach (var row in mine.Where(a => a.Month == c.Month))
                {
                    c.Same(s.Key, name + ": currency", YearBook.CompanyCurrency, row.Currency == f.Currency ? YearBook.CompanyCurrency : row.Currency);
                }
            }
        }

        if (c.Month.Month == 6)
        {
            c.Same("the company", "company fund: liability of the year", Math.Round(TestRules.CompanyFundBase * TestRules.CompanyFundRate, 0, MidpointRounding.AwayFromZero), f.CompanyFunds.Where(x => x.Status == "locked").Sum(x => x.Liability));
            var ids = f.CompanyFunds.Select(x => x.Id).ToHashSet();
            c.Same("the company", "company fund: recorded for the journal", f.CompanyFunds.Where(x => x.Status == "locked").Sum(x => x.Liability), f.Events.Where(e => ids.Contains(e.SourceId)).SelectMany(e => e.Facts).Sum(x => x.Amount));
        }

        c.Figures.Add($"in the fund's accounts {MonthCheck.Text(f.Fund.Where(e => e.On <= YearScript.MonthEnd(c.Month)).Sum(e => e.Amount))}");
    }

    // ------------------------------------------------------------------ 7: journal

    private void Journal(MonthCheck c, YearFacts f, YearFiles files)
    {
        // Only the newest version of what an event is about counts: a reopened run is recorded, taken back and recorded again.
        var live = f.Events.GroupBy(e => (e.Source, e.SourceId)).Select(g => g.OrderBy(e => e.Version).Last()).ToList();
        var ofMonth = live.Where(e => In(e.On, c.Month)).ToList();

        // Each component of the month: the payslips that count, against the runs' events less the reversals.
        var payroll = ofMonth.Where(e => e.Source is "hrm.pay_run" or "hrm.pay_result_reversal").SelectMany(e => e.Facts).GroupBy(x => x.Key).Select(g => (g.Key, Amount: g.Sum(x => x.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount);
        var payslips = f.Results.Where(r => r.Month == c.Month && !r.Reversed).SelectMany(r => r.Lines).GroupBy(l => l.Part).Select(g => (g.Key, Amount: g.Sum(l => l.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount);
        c.SameAll(payslips, payroll, k => ("the company", $"journal of the month: {k}"));

        // The same by department: each payslip that counts goes whole to the department its person is in at the month's end (or on the last working day).
        c.SameAll(book.Slips.Where(x => x.Month == c.Month && !x.Reversed).SelectMany(x => x.Lines.Select(l => (Unit: book.UnitOf(x.Person, c.Month), l.Key.Part, Amount: l.Value))).GroupBy(l => (l.Unit, l.Part)).Select(g => (g.Key, Amount: g.Sum(l => l.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount),
            ofMonth.Where(e => e.Source is "hrm.pay_run" or "hrm.pay_result_reversal").SelectMany(e => e.Facts).GroupBy(x => (x.Unit, Part: x.Key)).Select(g => (g.Key, Amount: g.Sum(x => x.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount),
            k => ("the company", $"journal by department: {k.Item2} " + (k.Item1 == YearFacts.NoUnit ? "without a department" : "of the " + k.Item1)));

        // Each claim's own entry, recorded at its approval: once, and with the claim's amount.
        c.SameAll(script.People.Select(p => (p.Key, Amount: book.Claimed(p.Key, c.Month))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount),
            ofMonth.Where(e => e.Source == "hrm.expense_claim.approved").GroupBy(e => f.Claims.GetValueOrDefault(e.SourceId, "(nobody)")).ToDictionary(g => g.Key, g => g.SelectMany(e => e.Facts).Sum(x => x.Amount)),
            k => (k, "journal: claims approved"));
        MedicalJournal(c, f, ofMonth);

        // And nothing else: an entry whose source or whose words nobody here expects would be counted by no other line (R-2440).
        var funds = f.CompanyFunds.Select(x => x.Id).ToHashSet();
        c.SameAll(new Dictionary<(string Source, string Key), decimal>(), ofMonth.SelectMany(e => e.Facts.Where(x => x.Amount != 0m && !Expected(e, x.Key, funds)).Select(x => (e.Source, x.Key, x.Amount))).GroupBy(x => (x.Source, x.Key)).ToDictionary(g => g.Key, g => g.Sum(x => Math.Abs(x.Amount))),
            k => ("the company", $"journal: an entry nobody expects, {k.Item1} {k.Item2}"));

        // Every run the script makes this month (the book knows them) is recorded and exported once, and no other run is.
        var expected = book.Slips.Where(x => x.Month == c.Month).GroupBy(x => x.Run).ToDictionary(g => g.Key, g => (decimal)RunsMade(c.Month, g.Key));
        var exported = f.Runs.Where(r => r.Month == c.Month && live.Any(e => e.Source == "hrm.pay_run" && e.SourceId == r.Id && e.Export is not null)).GroupBy(r => r.Run).ToDictionary(g => g.Key, g => (decimal)g.Count());
        c.SameAll(expected, exported, k => ("the company", $"{k} runs in the journal files"));

        // Money lent, and what was set aside, with the ledgers they come from.
        c.Same("the company", "journal: loans paid out", f.LoanEntries.Where(e => e.Kind == "disbursement" && In(e.On, c.Month) && !IsAdvance(f, e)).Sum(e => e.Amount), ofMonth.Where(e => e.Source == "hrm.loan.disbursed").SelectMany(e => e.Facts).Sum(x => x.Amount));
        foreach (var kind in new[] { "gratuity", "leave_encashment" })
        {
            c.Same("the company", $"journal: set aside for {kind.Replace('_', ' ')}", f.Accruals.Where(a => a.Kind == kind && a.Month == c.Month).Sum(a => a.Movement),
                ofMonth.Where(e => e.Source == "hrm.liability_accrual").SelectMany(e => e.Facts).Where(x => x.Key == kind).Sum(x => x.Amount));
        }

        foreach (var e in ofMonth.Where(e => e.Facts.Count > 0))
        {
            var ofLeave = e.Source == "hrm.liability_accrual" && e.Facts[0].Key == "leave_encashment";
            c.Same("the company", ofLeave ? "currency of the journal entry of the leave set aside" : $"currency of the journal entry {e.Source}", YearBook.CompanyCurrency,
                e.Currency == f.Currency ? YearBook.CompanyCurrency : e.Currency);
        }

        // The files made in this month's close, read as text: each balances, and each account holds what its events recorded.
        decimal debits = 0m;
        foreach (var file in files.Journals.Where(j => j.Month == c.Month))
        {
            var rows = file.Rows();
            static decimal Amount(string text) => text.Length == 0 ? 0m : decimal.Parse(text, CultureInfo.InvariantCulture);
            decimal debit = rows.Sum(r => Amount(r[4])), credit = rows.Sum(r => Amount(r[5]));
            debits += debit;
            c.Same("the company", $"journal file {files.Journals.IndexOf(file) + 1}: debit equals credit", debit, credit);
            var recorded = f.Events.Where(e => e.Export == file.Export).SelectMany(e => e.Facts).GroupBy(x => (x.Key, x.Unit)).Select(g => (g.Key, Amount: g.Sum(x => x.Amount))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount);
            var inFile = rows.Where(r => r[3].StartsWith("D-", StringComparison.Ordinal)).GroupBy(r => (Key: files.PartOf(r[3][2..]), Unit: r[7].Length == 0 ? YearFacts.NoUnit : f.UnitOfCode.GetValueOrDefault(r[7], r[7]))).Select(g => (g.Key, Amount: g.Sum(r => Amount(r[4]) - Amount(r[5])))).Where(x => x.Amount != 0m).ToDictionary(x => x.Key, x => x.Amount);
            c.SameAll(recorded, inFile, k => ("the company", $"journal file {files.Journals.IndexOf(file) + 1}: {k.Item1}" + (k.Item2 == YearFacts.NoUnit ? string.Empty : " of the " + k.Item2)));
        }

        c.Figures.Add($"debits in the month's files {MonthCheck.Text(debits)}");
    }

    /// <summary>
    /// The entries another line of the checks looks at, by source and, where a source has words of its own, by word. A new kind of entry in the journal belongs here only together with the check
    /// that compares its amount.
    /// </summary>
    private static bool Expected(StoredEvent e, string word, HashSet<Guid> funds) => e.Source switch
    {
        "hrm.pay_run" or "hrm.pay_result_reversal" or "hrm.expense_claim.approved" or "hrm.benefit_claim.approved" => true, // every word is compared above
        "hrm.loan.disbursed" => word == "disbursement",
        "hrm.loan.transfer" => word is Offsets.LoanOut or Offsets.LoanIn,
        "hrm.provident_fund.transfer" => word is Offsets.FundOut or Offsets.FundIn,
        "hrm.liability_accrual" => word is "gratuity" or "leave_encashment",
        "hrm.expense_claim.company_paid" => word == Offsets.Card,
        "hrm.travel_advance.recorded" => word is Offsets.AdvancePaid or Offsets.AdvanceUsed or Offsets.AdvanceReturned,
        "hrm.company_contributions" => funds.Contains(e.SourceId),
        _ => false,
    };

    /// <summary>How many runs of a kind the script makes in a month: a settlement for each leaver, a payment run for each claim, one of every other kind.</summary>
    private int RunsMade(DateOnly month, string run) => run is Runs.Settlement or Runs.Expense or Runs.Release ? book.Slips.Count(x => x.Month == month && x.Run == run) : 1;

    private static bool IsAdvance(YearFacts f, StoredLoanEntry entry) => f.Results.Any(r => r.Person == entry.Person && r.Run == Runs.Advance);

    // ------------------------------------------------------------------ 8: final things

    private void Final(MonthCheck c, YearFacts f, bool remember)
    {
        var now = f.Final.ToDictionary(r => (r.What, r.Id));
        foreach (var (key, before) in _final)
        {
            var same = now.TryGetValue(key, out var row) ? row.Hash == before.Hash ? "unchanged" : "changed" : "gone";
            c.Same(before.Person, $"{before.What} of {YearScript.Name(before.Month)}", "unchanged", same);
        }

        if (remember)
        {
            foreach (var (key, row) in now)
            {
                _final.TryAdd(key, row);
            }
        }

        c.Figures.Add($"{_final.Count.ToString("#,##0", CultureInfo.InvariantCulture)} final rows under watch");
    }

    // ------------------------------------------------------------------ 9: the results in one fingerprint

    /// <summary>
    /// Every result figure of the simulation as a line of text, by person, month and name: never an id, a generated code or the hour something was written (R-2116). Two runs of the same
    /// seed give the same lines, and where they do not, the first line that differs names the person, the month and the figure.
    /// </summary>
    public static IReadOnlyList<string> Figures(YearFacts f, YearFiles files)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(files);
        static string N(decimal v) => v.ToString("0.0000", CultureInfo.InvariantCulture);
        static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string Money(string currency) => currency == f.Currency ? YearBook.CompanyCurrency : currency; // the TEST company's currency code differs from run to run
        IEnumerable<string> lines =
        [
            .. f.Runs.Select(r => $"{D(r.Month)}|the company|{r.Run} run {r.Status}|{r.People}|{N(r.Gross)}|{N(r.Net)}|{N(r.Employer)}|{Money(r.Currency)}"),
            .. f.Results.Select(r => $"{D(r.Month)}|{r.Person}|{r.Run} payslip{(r.Reversed ? " reversed" : string.Empty)}|{N(r.Gross)}|{N(r.Deductions)}|{N(r.Net)}|{N(r.EmployerCost)}|{N(r.TaxableToDate)}|{N(r.TaxToDate)}|{N(r.SeparateTax)}"),
            .. f.Results.SelectMany(r => r.Lines.Select(l => $"{D(r.Month)}|{r.Person}|{r.Run} {new LineKey(l.Part, l.For)}{(r.Reversed ? " reversed" : string.Empty)}|{N(l.Amount)}")),
            .. f.Payments.Select(p => $"{D(p.PaidIn)}|{p.Person}|paid by {p.PaidByRun} for {D(p.ResultMonth)} {p.ResultRun} {p.Mode} {p.Status}|{N(p.Amount)}"),
            .. f.Batches.Select(b => $"{D(b.Month)}|the company|batch {b.Mode} of the {b.Run} run|{N(b.Total)}|{b.Lines}"),
            .. f.Batches.SelectMany(b => files.BankLines(b.Id).Select(l => $"{D(b.Month)}|the company|bank file of the {b.Run} run, account {l.Iban}|{N(l.Amount)}")),
            .. PartTwoFigures(f),
            .. f.LoanEntries.Select(e => $"{D(e.On)}|{e.Person}|loan {e.Kind}|{N(e.Amount)}"),
            .. f.Installments.Select(i => $"{D(i.Month)}|{i.Person}|installment {i.Seq} {i.Status}|{N(i.Principal)}|{N(i.Interest)}"),
            .. f.Leave.Select(e => $"{D(e.On)}|{e.Person}|leave {e.Type} {e.Year} {e.Kind} {(e.Expires is { } x ? D(x) : "-")}|{N(e.Quantity)}"),
            .. f.Fund.Select(e => $"{D(e.On)}|{e.Person}|fund {e.Kind}|{N(e.Amount)}"),
            .. f.Accruals.Select(a => $"{D(a.Month)}|{a.Person}|set aside {a.Kind} {a.Seq}|{N(a.Movement)}|{N(a.Balance)}|{Money(a.Currency)}"),
            .. f.Certificates.SelectMany(x => x.Figures.Select(g => $"{x.TaxYear}-07-01|{x.Person}|certificate {x.Version} {(x.Provisional ? "provisional" : "final")} {g.Key}|{N(g.Value)}")),
            .. f.CompanyFunds.Select(x => $"2032-06-30|the company|company fund {x.Status}|{N(x.Base)}|{N(x.Liability)}"),
            .. f.Events.SelectMany(e => e.Facts.Select(x => $"{D(e.On)}|the company|journal {e.Source} {e.Version} {x.Kind} {x.Key} of {x.Unit}|{N(x.Amount)}|{Money(e.Currency)}")),
            .. files.Journals.SelectMany(j => j.Rows().Select(r => $"{D(j.Month)}|the company|journal file, {r[3][..2]}{files.PartOf(r[3][2..])} of {f.UnitOfCode.GetValueOrDefault(r[7], r[7])}|{r[4]}|{r[5]}|{Money(r[6])}")),
        ];
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    public static string Hash(IReadOnlyList<string> figures) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', figures))));

    /// <summary>9: the figures of two runs of the same seed, line by line.</summary>
    public static MonthCheck SameTwice(DateOnly month, IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        var check = new MonthCheck("9", month);
        static Dictionary<string, decimal> Count(IEnumerable<string> lines) => lines.GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (decimal)g.Count(), StringComparer.Ordinal);
        Dictionary<string, decimal> a = Count(first), b = Count(second);
        foreach (var line in a.Keys.Union(b.Keys).Order(StringComparer.Ordinal))
        {
            var parts = line.Split('|', 4);
            check.Same(parts[1], $"{parts[2]} of {parts[0]} ({parts[3].Replace('|', ' ')}): how often in the first and in the second run", a.GetValueOrDefault(line), b.GetValueOrDefault(line));
        }

        return check;
    }
}

/// <summary>A journal file as it was downloaded: the month whose close made it, its export and its text.</summary>
internal sealed record JournalFile(DateOnly Month, Guid Export, string Text)
{
    /// <summary>The rows under the heading: journal, line, date, account, debit, credit, currency, department and the rest.</summary>
    public IReadOnlyList<string[]> Rows() => [.. Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.TrimEnd('\r').Split(','))];
}

/// <summary>A line of a bank file as the bank reads it.</summary>
internal sealed record BankLine(string Reference, string Iban, decimal Amount);

/// <summary>The files that leave the system, read as their receivers would: the bank's by payment batch, the bookkeeper's by export; and the script code of each component code in them.</summary>
internal sealed class YearFiles
{
    public Dictionary<Guid, string> Bank { get; } = [];

    public List<JournalFile> Journals { get; } = [];

    /// <summary>The payments in a batch's bank file (TEST layout: a letter, 28 places reference, 24 places IBAN, 12 places amount in the smallest unit).</summary>
    public IReadOnlyList<BankLine> BankLines(Guid batch) =>
        [.. Bank.GetValueOrDefault(batch, string.Empty).Split('\n').Where(l => l.StartsWith('D')).Select(l => new BankLine(l[1..29].Trim(), l[29..^12].Trim(), decimal.Parse(l[^12..], CultureInfo.InvariantCulture) / 100m))];

    public Dictionary<string, string> Codes { get; } = new(StringComparer.Ordinal);

    /// <summary>A copy with the text of every bank file or journal file changed (a proof).</summary>
    public YearFiles With(Func<string, string>? bank = null, Func<string, string>? journal = null)
    {
        var copy = new YearFiles();
        foreach (var (batch, text) in Bank)
        {
            copy.Bank[batch] = bank is null ? text : bank(text);
        }

        copy.Journals.AddRange(Journals.Select(j => journal is null ? j : j with { Text = journal(j.Text) }));
        foreach (var (code, part) in Codes)
        {
            copy.Codes[code] = part;
        }

        return copy;
    }

    public string PartOf(string code) => Codes.GetValueOrDefault(code, code);
}
