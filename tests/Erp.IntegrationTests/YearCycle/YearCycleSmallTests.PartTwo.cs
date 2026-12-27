namespace Erp.IntegrationTests.YearCycle;

/// <summary>The second part's figures of the book worked out by hand on paper (slice S1.83c); no database.</summary>
public sealed partial class YearCycleSmallTests
{
    private static Slip Of(YearBook book, string person, int year, int month, string run = Runs.Regular) =>
        book.Slips.Single(s => s.Person == person && s.Month == YearScript.Day(year, month, 1) && s.Run == run && !s.Reversed);

    /// <summary>What a claim still pays: its amount less what the company pays the card issuer less the advance (R-2058, R-2051).</summary>
    [Fact]
    public void FR_KRN_QAS_01_FR_HRM_EXP_04_FR_HRM_EXP_08_trips_and_cards_agree_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Full("s183"));
        decimal Open(int year, int month) => book.AdvanceOpen("TRAVEL", YearScript.Day(year, month, 1));

        // 11,500.50 claimed, 8,000 in hand: 3,500.50 with September's salary.
        Assert.Equal(3_500.50m, Of(book, "TRAVEL", 2031, 9).Of(Parts.Claim));

        // 6,000 in hand; 4,000 and 1,250.25 claimed: nothing is paid; 749.75 are left and given back in February.
        Assert.Equal(0m, Of(book, "TRAVEL", 2031, 12).Of(Parts.Claim));
        Assert.DoesNotContain(book.Slips, s => s.Person == "TRAVEL" && s.Run == Runs.Expense && s.Month == YearScript.Day(2032, 1, 1));
        Assert.Equal((0m, 2_000m, 749.75m, 0m), (Open(2031, 9), Open(2031, 12), Open(2032, 1), Open(2032, 2)));

        // 5,100.10 claimed, 1,000 in hand, 2,200 on the company's card: 1,900.10.
        Assert.Equal(1_900.10m, Of(book, "TRAVEL", 2032, 4, Runs.Expense).Of(Parts.Claim));

        // CARD: 4,700.40 less 4,200.15 by the company; everything by the company; the person pays the card; undone; too late.
        Assert.Equal([500.25m, 0m, 3_333.33m, 1_875m, 2_640m], new[] { (2031, 8), (2031, 10), (2032, 1), (2032, 3), (2032, 5) }.Select(m => Of(book, "CARD", m.Item1, m.Item2).Of(Parts.Claim)));
        Assert.Equal([1_875m, -1_875m], book.CardOf("CARD").Where(o => o.On.Month == 3).Select(o => o.Amount));
        Assert.DoesNotContain(book.CardOf("CARD"), o => o.On.Month == 6);
    }

    /// <summary>Pay in a second currency: the month's rate, four places, days, two places (R-2065); arrears at their own month's rate (R-2182); no tax (R-2066), nothing set aside (R-2183).</summary>
    [Fact]
    public void FR_KRN_QAS_01_FR_HRM_PAY_37_pay_in_a_second_currency_agrees_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Full("s183"));
        Assert.Equal((43.344494m, 44.296367m, 44.930949m), (YearScript.RateOf(YearScript.Day(2031, 7, 1)), YearScript.RateOf(YearScript.Day(2031, 10, 1)), YearScript.RateOf(YearScript.Day(2031, 12, 1))));

        // 1,852.78 x 43.344494 = 80,307.81159...
        var july = Of(book, "ABROAD", 2031, 7);
        Assert.Equal((80_307.81m, 80_307.81m, 0m), (july.Of(Parts.Abroad), july.Net, july.Of(Parts.Tax)));

        // October: 1,852.78 x 44.296367 = 82,071.4229 for the month; a day and a half of 31 not paid: x 29.5 / 31. With 82,071.42 or without rounding first it would be 78,100.22 (R-2441).
        Assert.Equal(78_100.23m, Of(book, "ABROAD", 2031, 10).Of(Parts.Abroad));

        // December was paid at 1,852.78, and is 2,010.35 as entered in January: 90,326.93 less 83,247.16, at December's rate, on January's payslip.
        Assert.Equal(7_079.77m, Of(book, "ABROAD", 2032, 1).Lines.Single(l => l.Key.For == YearScript.Day(2031, 12, 1)).Value);
        Assert.Equal((0m, 0m), (book.SetAside("ABROAD", "gratuity", YearScript.Day(2031, 12, 1)), book.SetAside("ABROAD", "leave_encashment", YearScript.Day(2031, 12, 1))));
    }

    /// <summary>The move to the second company: loan, leave, service, and the first company's income and tax (R-2067, R-2372, R-2376).</summary>
    [Fact]
    public void FR_KRN_QAS_01_FR_XM_30_the_move_to_the_second_company_agrees_with_figures_worked_by_hand()
    {
        var script = YearScript.Full("s183");
        var first = new YearBook(script);
        var there = YearScript.Second(script, first);
        var second = new YearBook(there);
        DateOnly february = YearScript.Day(2032, 2, 1), march = YearScript.Day(2032, 3, 1);

        // 36,000 over twelve months at 12 percent flat = 4,320: 3,000 and 360 a month. December to February are taken here, nine go along.
        Assert.Equal(3_360m, Of(first, YearScript.Mover, 2032, 2).Of(Parts.Loan));
        Assert.Equal((9, 27_000m, 3_240m), (first.StillToCome(YearScript.Mover).Count, first.StillToCome(YearScript.Mover).Sum(i => i.Principal), first.StillToCome(YearScript.Mover).Sum(i => i.Interest)));
        Assert.Equal((0m, 27_000m, 24_000m), (first.OwedAfter(YearScript.Mover, february), second.OwedAfter(YearScript.Mover, february), second.OwedAfter(YearScript.Mover, march)));
        Assert.Equal(3_360m, Of(second, YearScript.Mover, 2032, 3).Of(Parts.Loan));

        // Annual leave: five carried days until 31 March and three earned since; casual: two twelfths of ten.
        Assert.Equal([("ANNUAL", 5m, YearScript.Day(2032, 3, 31)), ("ANNUAL", 3m, null), ("CASUAL", 1.6667m, (DateOnly?)null)], first.LeaveTaken(YearScript.Mover));
        Assert.Equal(-5m, second.Leave.Single(e => e.Person == YearScript.Mover && e.Kind == "lapse").Quantity); // not used by then

        // Eight months of 95,200 and three days of leave paid out in December: 766,100; tax 5 percent of 166,100, settled in the last month here.
        Assert.Equal(new EarlierEmployer(766_100m, 8_305m), there.People.Single(p => p.Key == YearScript.Mover).Before);

        // There: 101,500 a month; the year 766,100 + 406,000 = 1,172,100, tax 28,605, less 8,305, over four months.
        Assert.Equal(5_075m, Of(second, YearScript.Mover, 2032, 3).Of(Parts.Tax));

        // Three whole years on 31 March, all of them owed by the second company; the first owes nothing from the last day on.
        Assert.Equal((0m, 217_500m), (first.SetAside(YearScript.Mover, "gratuity", february), second.SetAside(YearScript.Mover, "gratuity", march)));

        // The fund (S1.83f): a tenth of 68,000 from each side for eight months = 108,800, all of it goes along; there a tenth of 72,500 from each side is added every month.
        Assert.Equal(108_800m, first.FundTaken(YearScript.Mover));
        Assert.Equal(0m, first.Fund.Where(e => e.Person == YearScript.Mover).Sum(e => e.Amount));
        Assert.Equal((108_800m, 14_500m), (second.Fund.Single(e => e.Person == YearScript.Mover && e.Kind == "transfer_in").Amount, second.Fund.Where(e => e.Person == YearScript.Mover && e.Month == march && e.Kind != "transfer_in").Sum(e => e.Amount)));
    }

    /// <summary>Early salary (R-2377): what is paid early, what the month's payroll takes back and what is carried on.</summary>
    [Fact]
    public void FR_KRN_QAS_01_early_salary_agrees_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Alone(YearScript.EarlySalary()));

        // 50,000 + 20,000 + 1,500 less 100 and 1,000 tax (5 percent of 840,000 less 600,000, a twelfth) = 70,400; half of it on 20 October and the rest at the month's end.
        Assert.Equal(35_200m, Of(book, "EARLY", 2031, 10, Runs.Early).Net);
        Assert.Equal((35_200m, 1_000m), (Of(book, "EARLY", 2031, 10).Net, Of(book, "EARLY", 2031, 10).Of(Parts.Tax)));

        // April: all 70,400 on the 19th; then three of 30 days unpaid. The month is 45,000 + 18,000 + 1,500 less 100 and 650 = 63,750: nothing is left, and 6,650 too much was paid.
        var april = Of(book, "EARLY", 2032, 4);
        Assert.Equal((70_400m, 0m, 63_750m), (Of(book, "EARLY", 2032, 4, Runs.Early).Net, april.Net, april.Of(Parts.EarlyTaken)));
        Assert.Equal((650m, 64_500m), (april.Of(Parts.Tax), april.Gross));
        var may = Of(book, "EARLY", 2032, 5);
        Assert.Equal((6_650m, 63_750m), (may.Lines.Single(l => l.Key == new LineKey(Parts.EarlyTaken, YearScript.Day(2032, 4, 1))).Value, may.Net));
        Assert.Equal(0m, Of(book, "EARLY", 2032, 6).Of(Parts.EarlyTaken));
    }
}
