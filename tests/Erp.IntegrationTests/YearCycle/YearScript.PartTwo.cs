namespace Erp.IntegrationTests.YearCycle;

/// <summary>A business trip: asked for with an advance, what finance allows and pays out, and what is given back when the trip is done.</summary>
internal sealed record Trip(string Name, DateOnly AskedOn, DateOnly First, DateOnly Last, decimal Asked, decimal Allowed, DateOnly PaidOn)
{
    public (DateOnly On, decimal Amount)? Returned { get; init; }
}

/// <summary>
/// A purchase by card that is a line of a claim: its amount, whether the company or the person pays the card's bill, the day its statement is entered (never before the claim is
/// approved) and the day somebody finds that the match was wrong and undoes it.
/// </summary>
internal sealed record CardLine(decimal Amount, bool CompanyPays, DateOnly StatementOn, DateOnly? UndoneOn = null);

/// <summary>What a person brings along from the first company: since when the service counts, the leave of each type with its last day, the installments still to come, and the balance of the provident fund (S1.83f).</summary>
internal sealed record Brought(DateOnly ServiceFrom, IReadOnlyList<(string Type, decimal Days, DateOnly? Expires)> Leave, IReadOnlyList<Installment> Installments, decimal Fund);

/// <summary>The stories of the second part (slice S1.83c, R-2370 to R-2377): trips and cards, pay in another currency, and the move to the second company. Pure data, all numbers TEST ONLY.</summary>
internal sealed partial class YearScript
{
    public const string Mover = "TRANSFER";

    /// <summary>The first day in the second company.</summary>
    public static DateOnly MoveOn { get; } = Day(2032, 3, 1);

    private static IEnumerable<Story> PartTwo()
    {
        var old = Day(2029, 1, 15);
        yield return new Story("TRAVEL", "Three trips paid in advance: one spent beyond the advance, one with money given back, one partly on the company's card", old, [Since(old, 57_000m)])
        {
            Trips =
            [
                // 8,000 of 10,000 allowed; the claim is higher: the rest is paid with the salary.
                new Trip("first", Day(2031, 9, 2), Day(2031, 9, 8), Day(2031, 9, 11), 10_000m, 8_000m, Day(2031, 9, 4)),
                // Two claims use 5,250.25 of 6,000; what is left stays open over the month's end and is given back in February.
                new Trip("second", Day(2031, 12, 2), Day(2031, 12, 8), Day(2031, 12, 12), 6_000m, 6_000m, Day(2031, 12, 3)) { Returned = (Day(2032, 2, 9), 749.75m) },
                new Trip("third", Day(2032, 4, 5), Day(2032, 4, 12), Day(2032, 4, 15), 1_000m, 1_000m, Day(2032, 4, 7)),
            ],
            Claims =
            [
                new Claim(Day(2031, 9, 15), 11_500.50m, true) { Trip = "first" },
                new Claim(Day(2031, 12, 15), 4_000m, true) { Trip = "second" },
                new Claim(Day(2032, 1, 13), 1_250.25m, false) { Trip = "second" },
                new Claim(Day(2032, 4, 19), 5_100.10m, false) { Trip = "third", Card = new CardLine(2_200m, true, Day(2032, 4, 26)) },
            ],
        };
        yield return new Story("ABROAD", "Pay agreed in a second currency, another rate every month; a raise entered late", old,
            [Since(old, 1_852.78m), new PayFrom(Day(2031, 12, 1), 2_010.35m, Day(2032, 1, 14))])
        {
            Abroad = true,
            Opening = (1m, 1m),
            // Five days of November leave exactly what is carried over the year: nothing would be paid out for leave (there is no rule for that in another currency).
            Leave = [new LeaveAsk("ANNUAL", Day(2031, 11, 3), Day(2031, 11, 10), Day(2031, 11, 14)), new LeaveAsk("LWP", Day(2031, 10, 6), Day(2031, 10, 14), Day(2031, 10, 15), LastIsHalf: true)],
        };
        yield return new Story("CARD", "Card purchases: paid by the company, paid by the person, a wrong match undone, a statement that comes too late", old, [Since(old, 63_000m)])
        {
            Claims =
            [
                new Claim(Day(2031, 8, 12), 4_700.40m, true) { Card = new CardLine(4_200.15m, true, Day(2031, 8, 25)) },
                new Claim(Day(2031, 10, 14), 2_150m, true) { Card = new CardLine(2_150m, true, Day(2031, 10, 27)) }, // nothing is left to pay
                new Claim(Day(2032, 1, 12), 3_333.33m, true) { Card = new CardLine(3_000m, false, Day(2032, 1, 26)) }, // the person pays the card: the claim is paid in full
                new Claim(Day(2032, 3, 9), 1_875m, true) { Card = new CardLine(1_875m, true, Day(2032, 3, 22), Day(2032, 3, 29)) }, // undone: paid after all
                new Claim(Day(2032, 5, 11), 2_640m, true) { Card = new CardLine(2_640m, true, Day(2032, 6, 14)) }, // paid with May's salary on 6 June: the statement changes nothing
            ],
        };
        yield return new Story(Mover, "Moves to the second company on 1 March with service, leave, the provident fund and an open loan", Day(2028, 6, 1), [Since(Day(2028, 6, 1), 68_000m)])
        {
            Contributes = true,
            Loan = new Borrowing("flat", 36_000m, 12, Day(2031, 11, 18), Day(2031, 12, 1)),
            Leaves = new Leaving(Day(2032, 2, 20), MoveOn.AddDays(-1)) { ToSecondCompany = true },
        };
    }

    /// <summary>
    /// The second company through the same months: one colleague who is there all year, and the person who moves. What the mover brings is what the book says of the first company, and HR
    /// types the first company's income and tax as an earlier employer's (R-2372).
    /// </summary>
    public static YearScript Second(YearScript first, YearBook book)
    {
        var mover = first.People.Single(p => p.Key == Mover);
        var on = mover.Leaves!.LastDay.AddDays(1);
        var (income, tax) = book.Certificate(Mover, TaxYear(on));
        return new YearScript(first.Seed, first.Months.Count,
        [
            new Story("COLLEAGUE", "In the second company all year, same pay", Day(2030, 4, 1), [Since(Day(2030, 4, 1), 47_000m)]) { Contributes = true },
            new Story(Mover, "Comes from the first company on 1 March with service, leave, the provident fund and the rest of a loan", on, [Since(on, 72_500m)])
            {
                Before = new EarlierEmployer(income, tax),
                From = new Brought(mover.Joined, book.LeaveTaken(Mover), [.. book.StillToCome(Mover)], book.FundTaken(Mover)),
                Contributes = mover.Contributes,
                Loan = mover.Loan is null ? null : new Borrowing("brought", book.StillToCome(Mover).Sum(i => i.Principal), book.StillToCome(Mover).Count, on, on),
            },
        ])
        { IsSecond = true };
    }

    /// <summary>The TEST rate of a month: what one unit of the second currency is worth in the company's. Another one every month, with more places than money has; none is a real rate.</summary>
    public static decimal RateOf(DateOnly month) => 41.123457m + (month.Month * 0.317291m) - (month.Year == 2032 ? 1.508643m : 0m);

    /// <summary>The month whose rate is entered wrong first and corrected before the payroll: only the corrected one counts.</summary>
    public static DateOnly RateCorrectedIn { get; } = Day(2032, 2, 1);
}
