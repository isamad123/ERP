namespace Erp.IntegrationTests.YearCycle;

/// <summary>The kinds of run the book writes a payslip for (its own words; the facts are translated into them).</summary>
internal static class Runs
{
    public const string Regular = "regular";
    public const string Settlement = "final settlement";
    public const string Correction = "correction";
    public const string Bonus = "bonus";
    public const string Advance = "advance";
    public const string Expense = "expense payment";
    public const string Release = "held release";
    public const string Early = "early salary";
}

/// <summary>The components of the TEST pay structure by their script codes, and what each does to the net.</summary>
internal static class Parts
{
    public const string Basic = "BASIC";
    public const string House = "HOUSE";
    public const string Fuel = "FUEL";
    public const string Overtime = "OVERTIME";
    public const string PaidOutLeave = "LEAVE-PAID-OUT";
    public const string Forgotten = "ALLOWANCE";
    public const string Award = "AWARD";
    public const string Spot = "SPOT-BONUS";
    public const string Welfare = "WELFARE";
    public const string Late = "LATE";
    public const string Loan = "LOAN";
    public const string AdvancePaid = "ADVANCE-PAID";
    public const string Claim = "CLAIM";
    public const string Medical = "MEDICAL-CLAIM";
    public const string Released = "RELEASED";
    public const string FundEmployee = "FUND-EE";
    public const string FundEmployer = "FUND-ER";
    public const string SocialEmployee = "SOCIAL-EE";
    public const string SocialEmployer = "SOCIAL-ER";
    public const string Tax = "TAX";
    public const string Abroad = "PAY-ABROAD";
    public const string EarlyPaid = "EARLY-PAID";
    public const string EarlyTaken = "EARLY-TAKEN-BACK";
    public const string Gratuity = "GRATUITY";
    public const string LeaverLeave = "LEAVER-LEAVE";
    public const string NoticeRecovery = "NOTICE-RECOVERY";
    public const string LeaverLoan = "LEAVER-LOAN";

    private static readonly HashSet<string> Earnings = [Basic, House, Fuel, Overtime, PaidOutLeave, Forgotten, Award, Spot, Abroad, Gratuity, LeaverLeave];
    private static readonly HashSet<string> Reimbursements = [AdvancePaid, Claim, Medical, Released, EarlyPaid];
    private static readonly HashSet<string> EmployerCost = [FundEmployer, SocialEmployer];

    public static bool IsEarning(string part) => Earnings.Contains(part);

    public static bool IsReimbursement(string part) => Reimbursements.Contains(part);

    public static bool IsEmployerCost(string part) => EmployerCost.Contains(part);

    public static bool IsDeduction(string part) => !IsEarning(part) && !IsReimbursement(part) && !IsEmployerCost(part);
}

/// <summary>A line of an expected payslip: the component, and for arrears the month they belong to.</summary>
internal readonly record struct LineKey(string Part, DateOnly? For) : IComparable<LineKey>
{
    public int CompareTo(LineKey other)
    {
        var part = string.CompareOrdinal(Part, other.Part);
        return part != 0 ? part : Nullable.Compare(For, other.For);
    }

    public override string ToString() => For is { } m ? $"{Part} for {YearScript.Name(m)}" : Part;
}

/// <summary>What the book expects one person's result in one run to be.</summary>
internal sealed class Slip(string person, DateOnly month, string run)
{
    public string Person { get; } = person;

    public DateOnly Month { get; } = month;

    public string Run { get; } = run;

    public SortedDictionary<LineKey, decimal> Lines { get; } = [];

    /// <summary>Reversed before payment: it paid nothing and counts nowhere.</summary>
    public bool Reversed { get; set; }

    /// <summary>Income counted for tax in this result (at any rate), and the tax taken.</summary>
    public decimal Taxable { get; set; }

    public decimal Gross => Lines.Where(l => Parts.IsEarning(l.Key.Part)).Sum(l => l.Value);

    public decimal Deductions => Lines.Where(l => Parts.IsDeduction(l.Key.Part)).Sum(l => l.Value);

    public decimal EmployerCost => Lines.Where(l => Parts.IsEmployerCost(l.Key.Part)).Sum(l => l.Value);

    public decimal Net => Gross + Lines.Where(l => Parts.IsReimbursement(l.Key.Part)).Sum(l => l.Value) - Deductions;

    public decimal Of(string part) => Lines.Where(l => l.Key.Part == part).Sum(l => l.Value);

    public void Add(string part, decimal amount, DateOnly? earlierMonth = null)
    {
        if (amount != 0m)
        {
            var key = new LineKey(part, earlierMonth);
            Lines[key] = Lines.GetValueOrDefault(key) + amount;
        }
    }
}

/// <summary>An expected payment: whose result of which month and run is paid by the payment batches of which run.</summary>
internal sealed record Payment(DateOnly PaidIn, string PaidByRun, string Person, DateOnly ResultMonth, string ResultRun, decimal Amount);

/// <summary>Money that leaves the company: in which month and by which run, to whom, into which account (or in cash).</summary>
internal sealed record Transfer(DateOnly PaidIn, string PaidByRun, string Person, string Where, decimal Amount);

/// <summary>One installment as the book schedules it: the month it falls in, what it repays and the interest.</summary>
internal sealed record Installment(DateOnly Month, decimal Principal, decimal Interest);

/// <summary>An expected leave ledger entry.</summary>
internal sealed record LeaveEntry(string Person, string Type, int Year, DateOnly On, string Kind, decimal Quantity, DateOnly? Expires = null);

/// <summary>An expected movement of a fund account.</summary>
internal sealed record FundEntry(string Person, DateOnly Month, string Kind, decimal Amount);

/// <summary>
/// The independent bookkeeper of the year simulation (R-2112). It reads the script and the TEST rules as a person with a rule sheet would and works out every payslip, loan, leave
/// balance, tax and fund movement with its own arithmetic. <b>It never reads the database and uses no type of the product</b> (a unit test checks this file), so a wrong
/// formula in the product does not repeat here.
/// </summary>
internal sealed partial class YearBook
{
    private readonly YearScript _script;
    private readonly Dictionary<string, List<Installment>> _loans = new(StringComparer.Ordinal);
    private readonly List<LeaveEntry> _leave = [];
    private readonly List<Slip> _slips = [];
    private readonly List<Payment> _payments = [];
    private readonly List<FundEntry> _fund = [];
    private readonly Dictionary<string, decimal> _paidOutOnLeaving = new(StringComparer.Ordinal);

    /// <summary>True for the book that repeats the open defects (see the constructor); a repetition asks this and goes when its defect is corrected.</summary>
    public bool AsBuilt { get; }

    /// <param name="script">The people and dates.</param>
    /// <param name="asBuilt">
    /// False: the right book, the one every figure is held against. True: the same book with the open defects of <see cref="YearDefects"/> repeated on purpose. It only tells a
    /// difference that is exactly one of those from any other (R-2128): it never makes a figure right. While no defect is open both books are the same.
    /// </param>
    public YearBook(YearScript script, bool asBuilt = false)
    {
        _script = script;
        AsBuilt = asBuilt;
        foreach (var s in script.People)
        {
            if (s.Loan is { } loan)
            {
                _loans[s.Key] = Schedule(s, loan);
            }

            _leave.AddRange(LeaveOf(s));
        }

        foreach (var s in script.People)
        {
            _slips.AddRange(SlipsOf(s));
        }

        _payments.AddRange(PaymentsOf());
        _fund.AddRange(script.People.Where(p => p.Contributes).SelectMany(FundOf));
    }

    public IReadOnlyList<Slip> Slips => _slips;

    public IReadOnlyList<Payment> Payments => _payments;

    public IReadOnlyList<LeaveEntry> Leave => _leave;

    public IReadOnlyList<FundEntry> Fund => _fund;

    public IReadOnlyDictionary<string, List<Installment>> Loans => _loans;

    // ------------------------------------------------------------------ money helpers

    /// <summary>To two places, halves away from zero, as money is written on a payslip.</summary>
    private static decimal Money(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    /// <summary>To whole units, halves away from zero, as the TEST tax and social rules say.</summary>
    private static decimal Whole(decimal v) => Math.Round(v, 0, MidpointRounding.AwayFromZero);

    private static int DaysIn(DateOnly month) => DateTime.DaysInMonth(month.Year, month.Month);

    private static IEnumerable<DateOnly> Days(DateOnly month) => Enumerable.Range(0, DaysIn(month)).Select(month.AddDays);

    private static DateOnly MonthOf(DateOnly day) => new(day.Year, day.Month, 1);

    // ------------------------------------------------------------------ pay

    /// <summary>What is known about a person's basic when a month's payroll is made: entries keyed before that day. The corrected month's right salary is keyed after its first run.</summary>
    private static List<PayFrom> Known(Story s, DateOnly payrollOn, bool afterTheRun = false)
    {
        var known = s.Pay.Where(p => p.EnteredOn < payrollOn).ToList();
        if (s.Corrected is { } c && (YearScript.PayrollOn(c.Month) < payrollOn || (afterTheRun && YearScript.PayrollOn(c.Month) == payrollOn)))
        {
            known.Add(new PayFrom(c.Month, c.Basic, YearScript.PayrollOn(c.Month)));
        }

        return known;
    }

    private static bool Employed(Story s, DateOnly day) => day >= s.Joined && (s.Leaves is not { } l || day <= l.LastDay);

    /// <summary>The unpaid part of each day: a whole or a half.</summary>
    private static decimal UnpaidOn(Story s, DateOnly day) =>
        s.Leave.Where(a => a.Type == "LWP" && day >= a.First && day <= a.Last && !YearScript.IsWeekend(day)).Sum(a => a.LastIsHalf && day == a.Last ? 0.5m : 1m);

    /// <summary>
    /// Basic and house rent of a month, day by day: each day earns its day's salary divided by the days of the month, less what is unpaid. Pay agreed in the second currency is first turned
    /// into the company's at the month's own rate, to four places (R-2065); it has no house rent.
    /// </summary>
    private static (decimal Basic, decimal House) Earned(Story s, DateOnly month, List<PayFrom> known)
    {
        decimal basicDays = 0m;
        foreach (var day in Days(month).Where(d => Employed(s, d)))
        {
            var salary = known.Where(p => p.From <= day).OrderBy(p => p.From).Last().Basic;
            basicDays += (s.Abroad ? Math.Round(salary * YearScript.RateOf(month), 4, MidpointRounding.AwayFromZero) : salary) * (1m - UnpaidOn(s, day));
        }

        var n = DaysIn(month);
        return (Money(basicDays / n), s.Abroad ? 0m : Money(basicDays * TestRules.HousePercent / 100m / n));
    }

    private List<Slip> SlipsOf(Story s)
    {
        var mine = new List<Slip>();
        var paid = new Dictionary<DateOnly, (decimal Basic, decimal House)>(); // what each month has been paid so far, arrears included
        foreach (var month in _script.Months)
        {
            if (s.Joined > YearScript.MonthEnd(month) || (s.Leaves is { } gone && gone.LastDay < month))
            {
                continue;
            }

            // An advance and a bonus run of the month are made before its regular run, so its tax sees them.
            if (s.Loan is { Type: "advance" } advance && MonthOf(advance.AskedOn) == month)
            {
                var slip = new Slip(s.Key, month, Runs.Advance);
                slip.Add(Parts.AdvancePaid, advance.Principal);
                mine.Add(slip);
            }

            if (s.BonusRun && _script.BonusRunMonth == month)
            {
                var slip = new Slip(s.Key, month, Runs.Bonus);
                var bonus = Money(Known(s, YearScript.PayrollOn(month)).OrderBy(p => p.From).Last().Basic * TestRules.BonusRunPercent / 100m);
                slip.Add(Parts.Spot, bonus);
                slip.Add(Parts.Tax, Whole(bonus * TestRules.SeparateRate));
                slip.Taxable = bonus;
                mine.Add(slip);
            }

            foreach (var claim in s.Claims.Where(c => !c.ThroughPayroll && MonthOf(c.MadeOn) == month && StillPays(s, c) != 0m))
            {
                var slip = new Slip(s.Key, month, Runs.Expense);
                slip.Add(Parts.Claim, StillPays(s, claim));
                mine.Add(slip);
            }

            foreach (var bill in TreatmentsOf(s).Where(t => !t.ThroughPayroll && MonthOf(t.On) == month))
            {
                var slip = new Slip(s.Key, month, Runs.Expense);
                slip.Add(Parts.Medical, bill.Approved);
                mine.Add(slip);
            }

            if (s.Holds.FirstOrDefault(h => h.ReleasedByOwnRun && h.Month.AddMonths(1) == month) is { } held)
            {
                var slip = new Slip(s.Key, month, Runs.Release);
                slip.Add(Parts.Released, mine.Single(x => x.Month == held.Month && x.Run == Runs.Regular).Net, held.Month);
                mine.Add(slip);
            }

            if (s.LeftOutOf == month)
            {
                continue; // the month pays this person nothing
            }

            PayEarly(s, month, paid, mine);
            var settles = s.Leaves is { ToSecondCompany: false } leaving && leaving.LastDay <= YearScript.MonthEnd(month);
            mine.Add(Full(s, month, settles ? Runs.Settlement : Runs.Regular, Known(s, YearScript.PayrollOn(month)), paid, mine));
            if (s.Corrected is { } c && c.Month == month)
            {
                mine[^1].Reversed = true;
                paid.Remove(month);
                mine.Add(Full(s, month, Runs.Correction, Known(s, YearScript.PayrollOn(month), afterTheRun: true), paid, mine));
            }

            TakeEarlyBack(mine[^1]);
        }

        return mine;
    }

    /// <summary>A result that pays the month in full: the month's own pay, arrears of earlier months, inputs, contributions, loan and tax.</summary>
    private Slip Full(Story s, DateOnly month, string run, List<PayFrom> known, Dictionary<DateOnly, (decimal Basic, decimal House)> paid, List<Slip> before)
    {
        var slip = new Slip(s.Key, month, run);
        var own = Earned(s, month, known);
        var main = s.Abroad ? Parts.Abroad : Parts.Basic;
        slip.Add(main, own.Basic);
        slip.Add(Parts.House, own.House);
        if (!s.Abroad)
        {
            slip.Add(Parts.Fuel, TestRules.FuelFixed);
            slip.Add(Parts.Welfare, TestRules.WelfareFixed);
        }

        // Arrears: what each earlier month should have paid, as known now, less what it has been paid.
        decimal arrears = 0m;
        decimal basicArrears = 0m;
        foreach (var earlier in paid.Keys.Order().ToList())
        {
            var should = Earned(s, earlier, known);
            var had = paid[earlier];
            slip.Add(main, should.Basic - had.Basic, earlier);
            slip.Add(Parts.House, should.House - had.House, earlier);
            basicArrears += should.Basic - had.Basic;
            arrears += should.Basic - had.Basic + should.House - had.House;
            paid[earlier] = should;
        }

        paid[month] = own;
        decimal regular = own.Basic + own.House;
        decimal averaged = 0m;
        if (run != Runs.Correction)
        {
            if (s.Clock)
            {
                var (late, overtime) = YearScript.ClockMonth(month);
                var pay = Money(overtime.Count * 2m * TestRules.OvertimeTimes * TestRules.OvertimePerHour); // two hours each
                slip.Add(Parts.Overtime, pay);
                regular += pay;
                slip.Add(Parts.Late, Math.Max(0, late.Count - TestRules.LateDaysFree) * TestRules.LatePerDay);
                foreach (var back in YearScript.GivenBack.Where(b => MonthPaying(b.On) == month && _script.Months.Contains(b.Month)))
                {
                    slip.Add(Parts.Late, -LateBackOf(back), back.Month); // the closed month keeps its deduction; the next one gives it back
                }
            }

            var paidOut = -_leave.Where(e => e.Person == s.Key && e.Kind == "encashment" && e.On == YearScript.MonthEnd(month) && month.Month == 12).Sum(e => e.Quantity); // the leave year's end
            slip.Add(Parts.PaidOutLeave, Money(paidOut * TestRules.PaidOutLeavePerDay));
            regular += Money(paidOut * TestRules.PaidOutLeavePerDay);
            if (_script.Reopened is { } forgotten && forgotten.Month == month && forgotten.Person == s.Key)
            {
                slip.Add(Parts.Forgotten, forgotten.Forgotten);
                regular += forgotten.Forgotten;
            }

            foreach (var one in s.OneTimes.Where(o => o.Month == month))
            {
                slip.Add(one.Component, one.Amount);
                averaged += one.Component == Parts.Award ? one.Amount : 0m;
            }

            foreach (var claim in s.Claims.Where(c => c.ThroughPayroll && MonthOfPaying(s, c) == month))
            {
                slip.Add(Parts.Claim, StillPays(s, claim));
            }

            slip.Add(Parts.Medical, TreatmentsOf(s).Where(t => t.ThroughPayroll && MonthOf(t.On) == month).Sum(t => t.Approved));
        }

        if (s.Contributes)
        {
            // The TEST fund counts a difference of earlier months in the month it is paid; the TEST social contribution does not count it (R-3767).
            var fundBase = Math.Max(0m, own.Basic + basicArrears);
            slip.Add(Parts.FundEmployee, Money(fundBase * TestRules.FundRate));
            slip.Add(Parts.FundEmployer, Money(fundBase * TestRules.FundRate));
            var capped = Math.Min(own.Basic, TestRules.SocialCeiling);
            slip.Add(Parts.SocialEmployee, Whole(capped * TestRules.SocialEmployee));
            slip.Add(Parts.SocialEmployer, Whole(capped * TestRules.SocialEmployer));
        }

        if (run == Runs.Settlement)
        {
            Settle(s, slip);
        }
        else if (_loans.TryGetValue(s.Key, out var schedule) && run != Runs.Correction)
        {
            slip.Add(Parts.Loan, schedule.Where(i => i.Month == month).Sum(i => i.Principal + i.Interest));
        }

        if (s.Abroad)
        {
            return slip; // pay in another currency counts for no tax (R-2066)
        }

        slip.Taxable = regular + arrears + averaged;
        slip.Add(Parts.Tax, TaxOf(s, month, regular, arrears, averaged, before));
        return slip;
    }

    // ------------------------------------------------------------------ tax (the TEST rule)

    /// <summary>The TEST table: nothing up to the first bound, a rate of the excess up to the second, then a fixed amount and the top rate of the excess.</summary>
    public static decimal YearTax(decimal income, int taxYear) =>
        income <= TestRules.TaxFree ? 0m
        : income <= TestRules.TaxMiddle ? (income - TestRules.TaxFree) * TestRules.TaxMiddleRate
        : TestRules.TaxTopFixed + ((income - TestRules.TaxMiddle) * TestRules.TopRate(taxYear));

    /// <summary>
    /// A month's tax: the year's income is what was paid, what an earlier employer paid, this month, and this month's regular pay again for every month still to come (arrears and
    /// bonuses do not recur). Its tax, less the tax already taken, is spread over the months left. An averaged bonus adds the whole extra tax it causes at once. In the last month of
    /// the tax year, or of the employment, the rest is settled and too much is given back; in any other month nothing is given back.
    /// </summary>
    private static decimal TaxOf(Story s, DateOnly month, decimal regular, decimal inMonth, decimal averaged, List<Slip> before)
    {
        var year = YearScript.TaxYear(month);
        var lastOfYear = new DateOnly(year + 1, 6, 1);
        var knownLeaving = s.Leaves is { } l && l.HandedIn < YearScript.PayrollOn(month) ? MonthOf(l.LastDay) : (DateOnly?)null;
        var lastPaid = knownLeaving is { } k && k < lastOfYear ? k : lastOfYear;
        var left = ((lastPaid.Year - month.Year) * 12) + lastPaid.Month - month.Month + 1;
        var settled = left == 1;
        var earlier = before.Where(x => !x.Reversed && YearScript.TaxYear(x.Month) == year && x.Run != Runs.Bonus).ToList();
        var previous = s.Before is { } b && YearScript.TaxYear(s.Joined) == year ? b : new EarlierEmployer(0m, 0m);
        var income = earlier.Sum(x => x.Taxable) + previous.Income + regular + inMonth + (regular * (left - 1));
        var due = (YearTax(income, year) - earlier.Sum(x => x.Of(Parts.Tax)) - previous.Tax) / left;
        if (due < 0m && !settled)
        {
            due = 0m;
        }

        return Whole(due + (YearTax(income + averaged, year) - YearTax(income, year)));
    }

    // ------------------------------------------------------------------ loans

    /// <summary>The installments that payroll takes, after a skip or an early settlement.</summary>
    private static List<Installment> Schedule(Story s, Borrowing loan)
    {
        if (s.From is { } from)
        {
            return [.. from.Installments]; // the rest of a loan brought along: nothing is worked out again
        }

        var plan = new List<Installment>();
        var rate = loan.Type is "plain" or "advance" ? 0m : TestRules.LoanInterestPercent / 100m;
        if (loan.Type == "reducing")
        {
            // Equal payments; interest on what is still owed; the last payment takes what is left.
            var monthly = rate / 12m;
            var growth = 1m;
            for (var i = 0; i < loan.Installments; i++)
            {
                growth *= 1m + monthly;
            }

            var payment = Money(loan.Principal * monthly * growth / (growth - 1m));
            var owed = loan.Principal;
            for (var i = 0; i < loan.Installments; i++)
            {
                var interest = Money(owed * monthly);
                var principal = i == loan.Installments - 1 ? owed : payment - interest;
                plan.Add(new Installment(loan.FirstMonth.AddMonths(i), principal, interest));
                owed -= principal;
            }
        }
        else
        {
            var interest = Money(loan.Principal * rate * loan.Installments / 12m);
            for (var i = 0; i < loan.Installments; i++)
            {
                var last = i == loan.Installments - 1;
                var principalEach = Money(loan.Principal / loan.Installments);
                var interestEach = Money(interest / loan.Installments);
                plan.Add(new Installment(loan.FirstMonth.AddMonths(i), last ? loan.Principal - (principalEach * i) : principalEach, last ? interest - (interestEach * i) : interestEach));
            }
        }

        if (loan.SkipAskedOn is { } skip)
        {
            // The next installment not yet taken goes to the end with its own amounts.
            var next = plan.First(i => YearScript.PayrollOn(i.Month) > skip);
            plan.Remove(next);
            plan.Add(next with { Month = plan[^1].Month.AddMonths(1) });
        }

        if (loan.SettleAskedOn is { } settle)
        {
            // Everything left is taken at once, without further interest, in the first month that begins after the change (a changed schedule starts there, like a new loan's).
            var open = plan.Where(i => YearScript.PayrollOn(i.Month) > settle).ToList();
            plan.RemoveAll(open.Contains);
            plan.Add(new Installment(MonthOf(settle).AddMonths(1), open.Sum(i => i.Principal), 0m));
        }

        if (s.Leaves is { ToSecondCompany: false } gone)
        {
            plan.RemoveAll(i => i.Month >= MonthOf(gone.LastDay)); // the final settlement takes the rest
        }
        else if (s.Leaves is { } moved)
        {
            plan.RemoveAll(i => i.Month > MonthOf(moved.LastDay)); // the last payroll here takes its own; the rest goes along
        }

        return plan;
    }

    /// <summary>What a loan still owes after a month's payroll (principal).</summary>
    public decimal OwedAfter(string person, DateOnly month)
    {
        var story = _script.People.Single(p => p.Key == person);
        var paidOut = story.Loan!.Type == "advance" ? YearScript.PayrollOn(MonthOf(story.Loan.AskedOn)) : story.Loan.AskedOn;
        if (paidOut > YearScript.PayrollOn(month) || (story.Leaves is { } gone && MonthOf(gone.LastDay) <= month))
        {
            return 0m;
        }

        return story.Loan.Principal - _loans[person].Where(i => i.Month <= month).Sum(i => i.Principal);
    }

    // ------------------------------------------------------------------ final settlement

    /// <summary>The TEST settlement: gratuity of one basic for each whole year, leave paid out by the leave rule at a thirtieth of the basic a day, notice not given taken back the same way, the loan's rest.</summary>
    private void Settle(Story s, Slip slip)
    {
        var last = s.Leaves!.LastDay;
        var basic = s.Pay.Where(p => p.From <= last).OrderBy(p => p.From).Last().Basic;
        slip.Add(Parts.Gratuity, Whole(basic * WholeYears(s.Joined, last)));
        slip.Add(Parts.LeaverLeave, Whole(basic / 30m * _paidOutOnLeaving.GetValueOrDefault(s.Key)));
        var shortfall = s.Leaves.HandedIn.AddDays(TestRules.NoticeDays).DayNumber - last.DayNumber;
        slip.Add(Parts.NoticeRecovery, Whole(basic / 30m * Math.Max(0, shortfall)));
        if (s.Loan is { } loan)
        {
            slip.Add(Parts.LeaverLoan, loan.Principal - _loans[s.Key].Sum(i => i.Principal));
        }
    }

    /// <summary>Whole years of service, the last day included.</summary>
    public static int WholeYears(DateOnly joined, DateOnly last)
    {
        var years = 0;
        while (joined.AddYears(years + 1) <= last.AddDays(1))
        {
            years++;
        }

        return years;
    }

    // ------------------------------------------------------------------ leave

    /// <summary>
    /// Every entry the leave ledger must hold for a person by the end of the simulation: what was taken over, a day and a half of annual leave at each month's end, ten casual days a
    /// year (by the months begun for a joiner), what was taken, the year end (five annual days carried until 31 March, up to three paid out, the rest lost; casual leave all lost), and
    /// what is left of the carried days on 1 April.
    /// </summary>
    private List<LeaveEntry> LeaveOf(Story s)
    {
        var until = YearScript.PayrollOn(_script.Months[^1]);
        var last = s.Leaves?.LastDay;
        var entries = new List<LeaveEntry>();
        if (s.Joined < YearScript.First)
        {
            entries.Add(new LeaveEntry(s.Key, "ANNUAL", 2031, YearScript.First, "opening", s.Opening.Annual));
            entries.Add(new LeaveEntry(s.Key, "CASUAL", 2031, YearScript.First, "opening", s.Opening.Casual));
        }
        else
        {
            entries.Add(new LeaveEntry(s.Key, "CASUAL", s.Joined.Year, s.Joined, "grant", Math.Round(TestRules.CasualPerYear * (13 - s.Joined.Month) / 12m, 4)));
            entries.AddRange((s.From?.Leave ?? []).Select(b => new LeaveEntry(s.Key, b.Type, s.Joined.Year, s.Joined, "transfer_in", b.Days, b.Expires)));
        }

        if (new DateOnly(2032, 1, 1) <= until && s.Joined.Year < 2032 && last is not { Year: < 2032 })
        {
            entries.Add(new LeaveEntry(s.Key, "CASUAL", 2032, new DateOnly(2032, 1, 1), "grant", TestRules.CasualPerYear));
            if (last is { } d)
            {
                // Granted for the whole year, corrected to the months begun when the last day is known.
                entries.Add(new LeaveEntry(s.Key, "CASUAL", 2032, d, "grant", Math.Round(TestRules.CasualPerYear * d.Month / 12m, 4) - TestRules.CasualPerYear));
            }
        }

        for (var month = YearScript.First; YearScript.MonthEnd(month) <= until; month = month.AddMonths(1))
        {
            if (s.Joined > YearScript.MonthEnd(month) || (last is { } gone && gone < month))
            {
                continue;
            }

            var covered = Days(month).Count(d => Employed(s, d));
            var on = last is { } l && l < YearScript.MonthEnd(month) ? l : YearScript.MonthEnd(month);
            entries.Add(new LeaveEntry(s.Key, "ANNUAL", month.Year, on, "accrual", Math.Round(TestRules.AnnualPerMonth * covered / DaysIn(month), 4)));
        }

        foreach (var ask in s.Leave.Where(a => a.Type != "LWP"))
        {
            // One entry for the request, on its first day.
            entries.Add(new LeaveEntry(s.Key, ask.Type, ask.First.Year, ask.First, "usage", -YearScript.WorkingDays(ask.First, ask.Last).Count()));
        }

        // Somebody who left before the year is over is not part of the year end: the final settlement is all there is (R-2147).
        if (new DateOnly(2032, 1, 4) <= until && last is not { Year: < 2032 })
        {
            var end = new DateOnly(2031, 12, 31);
            foreach (var type in new[] { "ANNUAL", "CASUAL" })
            {
                var closing = entries.Where(e => e.Type == type && e.Year == 2031).Sum(e => e.Quantity);
                var carry = type == "ANNUAL" ? Math.Min(closing, TestRules.CarryCap) : 0m;
                var paidOut = type == "ANNUAL" ? Math.Min(closing - carry, TestRules.PayOutCap) : 0m;
                var lost = closing - carry - paidOut;
                Add(type, 2031, end, "carry_forward", -carry);
                Add(type, 2032, end.AddDays(1), "carry_forward", carry, end.AddDays(1).AddMonths(TestRules.CarryMonths).AddDays(-1));
                Add(type, 2031, end, "encashment", -paidOut);
                Add(type, 2031, end, "lapse", -lost);
            }

            var expires = new DateOnly(2032, 3, 31);
            if (expires < until && s.Leaves is not { ToSecondCompany: true })
            {
                var carried = entries.Where(e => e.Expires is not null && e.Year == 2032).Sum(e => e.Quantity);
                var used = -entries.Where(e => e.Type == "ANNUAL" && e.Kind == "usage" && e.Year == 2032 && e.On <= expires).Sum(e => e.Quantity);
                Add("ANNUAL", 2032, expires.AddDays(1), "lapse", -Math.Max(0m, carried - used));
            }
        }

        if (s.Leaves is { ToSecondCompany: true } moves)
        {
            GoAlong(s, moves.LastDay, entries);
        }
        else if (last is { } leftOn)
        {
            // Annual leave left on the last day is paid out by the settlement up to the same cap; casual leave is not. The settlement's run has locked the month, so the entry stands on
            // the first day of the next one (rule R-304: nothing is posted inside a locked month).
            var balance = entries.Where(e => e.Type == "ANNUAL" && e.Year == leftOn.Year && e.On <= leftOn).Sum(e => e.Quantity);
            _paidOutOnLeaving[s.Key] = Math.Min(Math.Max(0m, balance), TestRules.PayOutCap);
            Add("ANNUAL", leftOn.Year, MonthOf(leftOn).AddMonths(1), "encashment", -_paidOutOnLeaving[s.Key]);
        }

        return entries;

        void Add(string type, int year, DateOnly on, string kind, decimal quantity, DateOnly? until = null)
        {
            if (quantity != 0m)
            {
                entries.Add(new LeaveEntry(s.Key, type, year, on, kind, quantity, until));
            }
        }
    }

    // ------------------------------------------------------------------ what the company sets aside

    /// <summary>
    /// What the company owes a person if they left on the month's last day, by the TEST rules of the settlement: a basic for each whole year of service from the first year on, and up to
    /// three days of annual leave at a thirtieth of the basic. Somebody whose last day is over has been settled: nothing is set aside. Leave carried over the year end is still owed on
    /// 31 December, whichever side of midnight the carrying entries stand on.
    /// </summary>
    public decimal SetAside(string person, string kind, DateOnly month)
    {
        var s = _script.People.Single(p => p.Key == person);
        var end = YearScript.MonthEnd(month);
        if (s.Joined > end || s.Abroad)
        {
            return 0m; // of pay in another currency the wage is unknown: nothing is set aside, and HR is told so (R-2183)
        }

        if (s.Leaves is { } gone && gone.LastDay <= end)
        {
            return 0m; // settled, or gone to the second company, which owes it all from then on (R-2376, R-2379)
        }

        var basic = Known(s, YearScript.PayrollOn(month), afterTheRun: true).Where(p => p.From <= end).OrderBy(p => p.From).Last().Basic;
        return kind == "gratuity" ? Whole(basic * WholeYears(s.ServiceFrom, end)) : Whole(basic / 30m * DaysSetAside(s, end));
    }

    /// <summary>The annual leave that would be paid out on a month's last day.</summary>
    private decimal DaysSetAside(Story s, DateOnly end)
    {
        var mine = _leave.Where(e => e.Person == s.Key && e.Type == "ANNUAL").ToList();
        var days = mine.Where(e => e.On <= end).Sum(e => e.Quantity) + mine.Where(e => e.Kind == "carry_forward" && e.Quantity > 0m && e.On == end.AddDays(1)).Sum(e => e.Quantity);
        return Math.Min(Math.Max(0m, days), TestRules.PayOutCap);
    }

    /// <summary>The currency word of every amount set aside and of its journal entry: the company's own, also when nothing would be paid out.</summary>
    public const string CompanyCurrency = "the company's currency";

    /// <summary>The certificate's taxed income and tax deducted: what the payslips add up to. Income and tax at a rate of its own count once.</summary>
    public (decimal Income, decimal Tax) Certificate(string person, int taxYear)
    {
        var mine = _slips.Where(x => x.Person == person && !x.Reversed && YearScript.TaxYear(x.Month) == taxYear).ToList();
        return (mine.Sum(x => x.Taxable), mine.Sum(x => x.Of(Parts.Tax)));
    }

    // ------------------------------------------------------------------ the journal

    /// <summary>The department that bears a person's pay of a month: the one they are in on their last day of it, whole (nobody's pay is shared between two).</summary>
    public string UnitOf(string person, DateOnly month)
    {
        var s = _script.People.Single(p => p.Key == person);
        var end = YearScript.MonthEnd(month);
        return YearScript.UnitOn(s, s.Leaves is { } gone && gone.LastDay < end ? gone.LastDay : end);
    }

    /// <summary>What a person's claims of a month cost the company: recorded when the claim is approved, on the day it is made, whichever way it is paid.</summary>
    public decimal Claimed(string person, DateOnly month) => _script.People.Single(p => p.Key == person).Claims.Where(c => MonthOf(c.MadeOn) == month).Sum(c => c.Amount);

    // ------------------------------------------------------------------ payments

    /// <summary>The month whose batches pay a payslip, or null when it is never paid as itself: a reversed one, and a held one that a release run pays as its own result. A salary held and
    /// released with the next month is paid in that next month, so asked in its own month it is not paid yet, and asked later it is.</summary>
    public DateOnly? PaidIn(string person, DateOnly month, string run, bool reversed) =>
        reversed ? null : _payments.SingleOrDefault(p => p.Person == person && p.ResultMonth == month && p.ResultRun == run)?.PaidIn;

    /// <summary>Every payment by the account it must reach: a percentage of the payslip's net to two places, and what is left to the last account.</summary>
    public IEnumerable<Transfer> TransfersOf(DateOnly month)
    {
        foreach (var payment in _payments.Where(p => p.PaidIn == month))
        {
            var left = payment.Amount;
            foreach (var account in _script.AccountsOf(payment.Person))
            {
                var amount = account.Percent is { } percent ? Money(payment.Amount * percent / 100m) : left;
                left -= amount;
                yield return new Transfer(payment.PaidIn, payment.PaidByRun, payment.Person, account.Where, amount);
            }
        }
    }

    /// <summary>Every result is paid by the batches of its own run, except a reversed one (never) and a held one (with the next month's regular run, or by its release run's own result).</summary>
    private IEnumerable<Payment> PaymentsOf()
    {
        foreach (var slip in _slips.Where(x => !x.Reversed && x.Net != 0m))
        {
            var story = _script.People.Single(p => p.Key == slip.Person);
            var hold = slip.Run == Runs.Regular ? story.Holds.FirstOrDefault(h => h.Month == slip.Month) : null;
            if (hold is { ReleasedByOwnRun: true })
            {
                continue; // paid as the release run's own result
            }

            yield return new Payment(hold is null ? slip.Month : slip.Month.AddMonths(1), slip.Run, slip.Person, slip.Month, slip.Run, slip.Net);
        }
    }

    // ------------------------------------------------------------------ the fund

    /// <summary>What was brought from the first company, both shares of each month, a withdrawal, all of it leaving with a person who moves, and the year's profit on the balance of 30 June.</summary>
    private IEnumerable<FundEntry> FundOf(Story s)
    {
        var entries = new List<FundEntry>();
        if (s.From is { Fund: > 0m } brought)
        {
            entries.Add(new FundEntry(s.Key, MonthOf(s.Joined), "transfer_in", brought.Fund));
        }

        foreach (var slip in _slips.Where(x => x.Person == s.Key && !x.Reversed))
        {
            entries.Add(new FundEntry(s.Key, slip.Month, "employee_contribution", slip.Of(Parts.FundEmployee)));
            entries.Add(new FundEntry(s.Key, slip.Month, "employer_contribution", slip.Of(Parts.FundEmployer)));
        }

        if (s.Withdraws is { } w && w.On <= YearScript.PayrollOn(_script.Months[^1]))
        {
            entries.Add(new FundEntry(s.Key, MonthOf(w.On), "withdrawal", -w.Amount));
        }

        if (s.Leaves is { ToSecondCompany: true } moves)
        {
            entries.Add(new FundEntry(s.Key, MonthOf(moves.LastDay.AddDays(1)), "transfer_out", -entries.Sum(e => e.Amount)));
        }

        var yearEnd = new DateOnly(2032, 6, 1);
        if (_script.Months.Contains(yearEnd.AddMonths(1)))
        {
            var balance = entries.Where(e => e.Month <= yearEnd).Sum(e => e.Amount);
            entries.Add(new FundEntry(s.Key, yearEnd, "profit", Math.Round(balance * TestRules.FundProfitPercent / 100m, 4, MidpointRounding.AwayFromZero)));
        }

        return entries.Where(e => e.Amount != 0m);
    }
}
