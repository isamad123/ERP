namespace Erp.IntegrationTests.YearCycle;

/// <summary>One line of the tie-out table: a kind of money and what each book that knows it says. The first is what the others are held against.</summary>
internal sealed record TieOutRow(string What, IReadOnlyList<(string Book, decimal Amount)> Amounts)
{
    public bool Agrees => Amounts.All(a => a.Amount == Amounts[0].Amount);

    public decimal Difference => Amounts.Max(a => a.Amount) - Amounts.Min(a => a.Amount);

    public decimal? Of(string book) => Amounts.Where(a => a.Book == book).Select(a => (decimal?)a.Amount).FirstOrDefault();
}

/// <summary>
/// The monthly tie-out of the simulated company (slice S1.83c, CR-202, R-2375): payslips, journal, bank files and ledgers beside each other. It reads stored rows and the files only,
/// never the independent book: it shows that the system agrees with itself. A line stands in the table only in a month that has such money.
/// </summary>
internal static class YearTieOut
{
    public const string Payslips = "payslips";
    public const string Journal = "journal";
    public const string Bank = "bank files and cash";
    public const string Ledger = "ledger or list";

    public static IReadOnlyList<string> Books { get; } = [Payslips, Journal, Bank, Ledger];

    public static IReadOnlyList<TieOutRow> Of(DateOnly month, YearFacts f, YearFiles files)
    {
        ArgumentNullException.ThrowIfNull(f);
        ArgumentNullException.ThrowIfNull(files);
        bool In(DateOnly day) => day >= month && day <= YearScript.MonthEnd(month);
        var results = f.Results.Where(r => r.Month == month && !r.Reversed).ToList();
        var lines = results.SelectMany(r => r.Lines).ToList();
        var facts = f.Events.GroupBy(e => (e.Source, e.SourceId)).Select(g => g.OrderBy(e => e.Version).Last()).Where(e => In(e.On)).SelectMany(e => e.Facts.Select(x => (e.Source, x.Kind, x.Key, x.Amount))).ToList();
        var payroll = facts.Where(x => x.Source is "hrm.pay_run" or "hrm.pay_result_reversal").ToList();
        decimal Slip(params string[] parts) => lines.Where(l => parts.Contains(l.Part)).Sum(l => l.Amount);
        decimal Run(params string[] parts) => payroll.Where(x => parts.Contains(x.Key)).Sum(x => x.Amount);
        decimal Entry(string source, string key) => facts.Where(x => x.Source == source && x.Key == key).Sum(x => x.Amount);
        decimal Taken(bool advance) => f.Advances(month, advance);

        // The net: what is on the payslips, what the journal's earnings and deductions leave, and what was sent. A salary held back and not paid as itself is counted with what was sent.
        var paidFor = f.Payments.Where(p => p.ResultMonth == month).GroupBy(p => (p.Person, p.ResultRun)).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        var held = results.Where(r => r.Run == Runs.Regular && f.PartTwo.Holds.Any(h => h.Person == r.Person && h.Month == month) && !paidFor.ContainsKey((r.Person, r.Run))).Sum(r => r.Net);
        var net = payroll.Sum(x => Parts.IsEarning(x.Key) || Parts.IsReimbursement(x.Key) ? x.Amount : Parts.IsDeduction(x.Key) ? -x.Amount : 0m);
        var sent = f.Batches.Where(b => b.Month == month && b.Mode == "bank_transfer").SelectMany(b => files.BankLines(b.Id)).Sum(l => l.Amount);
        var inHand = f.Payments.Where(p => p.PaidIn == month && p.Mode != "bank_transfer").Sum(p => p.Amount);
        var earlier = f.Payments.Where(p => p.PaidIn == month && p.ResultMonth != month).Sum(p => p.Amount); // a salary of an earlier month released into this one's payment
        var later = f.Payments.Where(p => p.ResultMonth == month && p.PaidIn != month).Sum(p => p.Amount);

        // Loan money the journal records outside the payroll's own entry: none here, for everybody repays through the payroll. A second entry of the same repayment would show (R-2440).
        var repaid = facts.Where(x => x.Kind == "loan" && x.Source is not ("hrm.pay_run" or "hrm.pay_result_reversal" or "hrm.loan.disbursed" or "hrm.loan.transfer")).Sum(x => x.Amount);
        List<TieOutRow> rows =
        [
            new("net pay (a held salary counts as sent when it is paid)", [(Payslips, results.Sum(r => r.Net)), (Journal, net), (Bank, sent + inHand - earlier + later + held)]),
            new("gross pay", [(Payslips, results.Sum(r => r.Gross)), (Journal, payroll.Where(x => Parts.IsEarning(x.Key)).Sum(x => x.Amount)), (Ledger, f.Runs.Where(r => r.Month == month && r.Status is "locked" or "paid" or "posted" or "closed").Sum(r => r.Gross) - f.Results.Where(r => r.Month == month && r.Reversed).Sum(r => r.Gross))]),
            new("payments sent", [(Ledger, f.Batches.Where(b => b.Month == month).Sum(b => b.Total)), (Bank, sent + inHand)]),
            new("income tax", [(Payslips, Slip(Parts.Tax)), (Journal, Run(Parts.Tax))]),
            new("fund contributions, both shares", [(Payslips, Slip(Parts.FundEmployee, Parts.FundEmployer)), (Journal, Run(Parts.FundEmployee, Parts.FundEmployer)), (Ledger, f.Fund.Where(e => In(e.On) && e.Kind is "employee_contribution" or "employer_contribution").Sum(e => e.Amount))]),
            new("social contributions, both shares", [(Payslips, Slip(Parts.SocialEmployee, Parts.SocialEmployer)), (Journal, Run(Parts.SocialEmployee, Parts.SocialEmployer))]),
            new("loans and advances taken back", [(Payslips, Slip(Parts.Loan, Parts.LeaverLoan)), (Journal, Run(Parts.Loan, Parts.LeaverLoan) + repaid), (Ledger, f.LoansTakenBack(month))]),
            new("salary advances paid", [(Payslips, Slip(Parts.AdvancePaid)), (Journal, Run(Parts.AdvancePaid)), (Ledger, Taken(advance: true))]),
            new("loans paid out", [(Ledger, Taken(advance: false)), (Journal, Entry("hrm.loan.disbursed", "disbursement"))]),
            new("loan moved to the second company", [(Ledger, -f.LoanEntries.Where(e => In(e.On) && e.Kind == Offsets.LoanOut).Sum(e => e.Amount)), (Journal, Entry("hrm.loan.transfer", Offsets.LoanOut))]),
            new("loan that came from the first company", [(Ledger, f.LoanEntries.Where(e => In(e.On) && e.Kind == Offsets.LoanIn).Sum(e => e.Amount)), (Journal, Entry("hrm.loan.transfer", Offsets.LoanIn))]),
            new("fund moved to the second company", [(Ledger, -f.Fund.Where(e => In(e.On) && e.Kind == "transfer_out").Sum(e => e.Amount)), (Journal, Entry("hrm.provident_fund.transfer", Offsets.FundOut))]),
            new("fund that came from the first company", [(Ledger, f.Fund.Where(e => In(e.On) && e.Kind == "transfer_in").Sum(e => e.Amount)), (Journal, Entry("hrm.provident_fund.transfer", Offsets.FundIn))]),
            new("set aside for gratuity", [(Ledger, f.Accruals.Where(a => a.Kind == "gratuity" && a.Month == month).Sum(a => a.Movement)), (Journal, Entry("hrm.liability_accrual", "gratuity"))]),
            new("set aside for leave", [(Ledger, f.Accruals.Where(a => a.Kind == "leave_encashment" && a.Month == month).Sum(a => a.Movement)), (Journal, Entry("hrm.liability_accrual", "leave_encashment"))]),
            new("claims approved", [(Ledger, f.PartTwo.Claims.Where(k => k.Month == month).Sum(k => k.Approved)), (Journal, facts.Where(x => x.Source == "hrm.expense_claim.approved").Sum(x => x.Amount))]),
            new("claims paid to people", [(Payslips, Slip(Parts.Claim)), (Journal, Run(Parts.Claim)), (Ledger, f.PartTwo.Claims.Where(k => k.PaidIn == month).Sum(k => k.Approved - k.ByCompany - k.ByAdvance))]),
            new("medical claims approved", [(Ledger, f.PartTwo.Treatments.Where(k => In(k.On)).Sum(k => k.Approved)), (Journal, facts.Where(x => x.Source == "hrm.benefit_claim.approved").Sum(x => x.Amount))]),
            new("medical claims paid to people", [(Payslips, Slip(Parts.Medical)), (Journal, Run(Parts.Medical)), (Ledger, f.PartTwo.Treatments.Where(k => In(k.On) && k.Payment == "paid").Sum(k => k.Approved))]),
            new("card purchases the company pays", [(Ledger, f.PartTwo.Claims.Where(k => k.Month == month).Sum(k => k.ByCompany)), (Journal, Entry("hrm.expense_claim.company_paid", Offsets.Card))]),
            .. new[] { ("paid", Offsets.AdvancePaid, "paid out"), ("applied", Offsets.AdvanceUsed, "used by claims"), ("returned", Offsets.AdvanceReturned, "given back") }.Select(k =>
                new TieOutRow("travel advances " + k.Item3, [(Ledger, f.PartTwo.Advances.Where(a => In(a.On) && a.Kind == k.Item1).Sum(a => a.Amount)), (Journal, Entry("hrm.travel_advance.recorded", k.Item2))])),
        ];
        if (month.Month == 6)
        {
            // The year's certificates against the year's payslips, everybody together.
            var year = YearScript.TaxYear(month);
            var ofYear = f.Results.Where(r => r.TaxYear == year && !r.Reversed && r.Run != Runs.Release).ToList();
            var certificates = f.Certificates.Where(x => x.TaxYear == year).GroupBy(x => x.Person).Select(g => g.OrderBy(x => x.Version).Last()).ToList();
            rows.Add(new("tax certificates of the year: tax", [(Payslips, ofYear.SelectMany(r => r.Lines).Where(l => l.Part == Parts.Tax).Sum(l => l.Amount)), (Ledger, certificates.Sum(x => x.Figures.GetValueOrDefault("taxDeducted")))]));
            rows.Add(new("tax certificates of the year: gross pay", [(Payslips, ofYear.Sum(r => r.Gross)), (Ledger, certificates.Sum(x => x.Figures.GetValueOrDefault("gross")))]));
        }

        return [.. rows.Where(r => r.Amounts.Any(a => a.Amount != 0m))];
    }

    private static bool Of(StoredLoanEntry e, YearFacts f) => f.Results.Any(r => r.Person == e.Person && r.Run == Runs.Advance);

    /// <summary>Money lent in a month by the loan ledger: salary advances, or every other loan.</summary>
    private static decimal Advances(this YearFacts f, DateOnly month, bool advance) =>
        f.LoanEntries.Where(e => e.Kind == "disbursement" && e.On >= month && e.On <= YearScript.MonthEnd(month) && Of(e, f) == advance).Sum(e => e.Amount);

    /// <summary>
    /// What the month's payroll took back by the loan books: the installments that name a payslip line of the month (principal and interest), and the entry of a final
    /// settlement that took the rest at once (it is dated on the day it is paid).
    /// </summary>
    private static decimal LoansTakenBack(this YearFacts f, DateOnly month)
    {
        var installments = f.Installments.Where(i => i.TakenIn == month).ToList();
        var settled = f.Results.Where(r => r.Month == month && r.Run == Runs.Settlement).Select(r => r.Person).ToHashSet();
        return installments.Sum(i => i.Principal + i.Interest)
            - f.LoanEntries.Where(e => settled.Contains(e.Person) && e.Kind == "settlement_recovery").Sum(e => e.Amount);
    }
}
