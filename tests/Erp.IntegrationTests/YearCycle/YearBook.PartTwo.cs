namespace Erp.IntegrationTests.YearCycle;

/// <summary>What the book expects of one claim: approved, what the company pays the card issuer for, what the trip's advance covers, and what the person still gets.</summary>
internal sealed record ClaimFigures(string Person, DateOnly Month, decimal Approved, decimal ByCompany, decimal ByAdvance, decimal Left);

/// <summary>A movement the journal records with a word of its own: money of a trip's advance, a card line the company pays (negative: undone), or the rest of a loan that moves.</summary>
internal sealed record Offset(string Person, DateOnly On, string Key, decimal Amount);

/// <summary>The words of those movements in the journal.</summary>
internal static class Offsets
{
    public const string AdvancePaid = "travel_advance_paid";
    public const string AdvanceUsed = "travel_advance_applied";
    public const string AdvanceReturned = "travel_advance_returned";
    public const string Card = "company_card";
    public const string LoanOut = "transfer_out";
    public const string LoanIn = "transfer_in";
    public const string FundOut = "provident_fund_transfer_out";
    public const string FundIn = "provident_fund_transfer_in";
}

/// <summary>The book's pages of the second part (slice S1.83c): trips, company card, and what a person takes to the second company. The same rule as for the rest: nothing of the product.</summary>
internal sealed partial class YearBook
{
    private readonly Dictionary<string, List<(string Type, decimal Days, DateOnly? Expires)>> _alongLeave = new(StringComparer.Ordinal);

    /// <summary>The leave a person takes to the second company, each part with the last day to use it.</summary>
    public IReadOnlyList<(string Type, decimal Days, DateOnly? Expires)> LeaveTaken(string person) => _alongLeave.GetValueOrDefault(person) ?? [];

    /// <summary>The installments of a mover's loan the first company has not taken: one a month, from the first month in the second company.</summary>
    public IReadOnlyList<Installment> StillToCome(string person)
    {
        var s = _script.People.Single(p => p.Key == person);
        if (s.Loan is null)
        {
            return [];
        }

        var here = _loans[person].Select(i => i.Month).ToHashSet();
        return [.. Schedule(s with { Leaves = null }, s.Loan!).Where(i => !here.Contains(i.Month))];
    }

    // ------------------------------------------------------------------ trips and cards

    /// <summary>
    /// Every movement of a person's travel advances: what finance pays out, what each claim of the trip uses the day it is approved (all that is open, but never more than the claim), and
    /// what is given back. Nothing is ever taken from the salary.
    /// </summary>
    public IReadOnlyList<Offset> AdvancesOf(string person)
    {
        var s = _script.People.Single(p => p.Key == person);
        var moves = new List<Offset>();
        foreach (var trip in s.Trips)
        {
            var open = trip.Allowed;
            moves.Add(new Offset(person, trip.PaidOn, Offsets.AdvancePaid, trip.Allowed));
            foreach (var claim in s.Claims.Where(c => c.Trip == trip.Name).OrderBy(c => c.MadeOn))
            {
                var used = Math.Min(open, claim.Amount);
                open -= used;
                moves.Add(new Offset(person, claim.MadeOn, Offsets.AdvanceUsed, used));
            }

            if (trip.Returned is { } back)
            {
                moves.Add(new Offset(person, back.On, Offsets.AdvanceReturned, back.Amount));
            }
        }

        return [.. moves.Where(m => m.Amount != 0m)];
    }

    /// <summary>What a person still has of the advances at a month's end.</summary>
    public decimal AdvanceOpen(string person, DateOnly month) =>
        AdvancesOf(person).Where(m => m.On <= YearScript.MonthEnd(month)).Sum(m => m.Key == Offsets.AdvancePaid ? m.Amount : -m.Amount);

    private decimal AdvanceUsedBy(Story s, Claim claim) =>
        claim.Trip is null ? 0m : AdvancesOf(s.Key).Where(m => m.Key == Offsets.AdvanceUsed && m.On == claim.MadeOn).Sum(m => m.Amount);

    /// <summary>Whether the statement comes while the claim is not paid yet: after the payroll day of the claim's month it changes no money (R-2051).</summary>
    private static bool InTime(Claim claim) => claim.Card is { CompanyPays: true } card && card.StatementOn < YearScript.PayrollOn(MonthOf(claim.MadeOn));

    /// <summary>What the company pays the card issuer in a person's place, the day it is known, and what an undone match takes back.</summary>
    public IReadOnlyList<Offset> CardOf(string person)
    {
        var moves = new List<Offset>();
        foreach (var card in _script.People.Single(p => p.Key == person).Claims.Where(InTime).Select(c => c.Card!))
        {
            moves.Add(new Offset(person, card.StatementOn, Offsets.Card, card.Amount));
            if (card.UndoneOn is { } undone)
            {
                moves.Add(new Offset(person, undone, Offsets.Card, -card.Amount));
            }
        }

        return moves;
    }

    private static decimal ByCompany(Claim claim) => InTime(claim) && claim.Card!.UndoneOn is null ? claim.Card.Amount : 0m;

    /// <summary>What a claim still pays the person: its amount, less what the company pays the card issuer, less the advance (R-2058).</summary>
    private decimal StillPays(Story s, Claim claim) => claim.Amount - ByCompany(claim) - AdvanceUsedBy(s, claim);

    /// <summary>Every claim made in a month, as it stands when the month's payroll is done.</summary>
    public IReadOnlyList<ClaimFigures> ClaimsOf(DateOnly month) =>
    [
        .. _script.People.SelectMany(s => s.Claims.Where(c => MonthOf(c.MadeOn) == month).Select(c => new ClaimFigures(s.Key, month, c.Amount, ByCompany(c), AdvanceUsedBy(s, c), StillPays(s, c)))),
    ];

    /// <summary>The movements of a kind of their own in a month's journal, by their word; the rest of a loan and the fund's balance leave one company and enter the other on the day of the move.</summary>
    public IReadOnlyList<Offset> OffsetsOf(DateOnly month) =>
    [
        .. _script.People.SelectMany(s => AdvancesOf(s.Key).Concat(CardOf(s.Key)).Concat(LoanMoveOf(s)).Concat(FundMoveOf(s))).Where(m => MonthOf(m.On) == month),
    ];

    private IEnumerable<Offset> LoanMoveOf(Story s)
    {
        if (s.From is not null && s.Loan is { } brought)
        {
            yield return new Offset(s.Key, s.Joined, Offsets.LoanIn, brought.Principal);
        }
        else if (s.Leaves is { ToSecondCompany: true } moves && s.Loan is not null)
        {
            yield return new Offset(s.Key, moves.LastDay.AddDays(1), Offsets.LoanOut, StillToCome(s.Key).Sum(i => i.Principal));
        }
    }

    /// <summary>Everything a person has in the fund of the first company on the last day goes along (S1.83f); the first company keeps nothing of it.</summary>
    public decimal FundTaken(string person) => -_fund.Where(e => e.Person == person && e.Kind == "transfer_out").Sum(e => e.Amount);

    private IEnumerable<Offset> FundMoveOf(Story s)
    {
        if (s.From is { Fund: > 0m } brought)
        {
            yield return new Offset(s.Key, s.Joined, Offsets.FundIn, brought.Fund);
        }
        else if (s.Leaves is { ToSecondCompany: true } moves && FundTaken(s.Key) > 0m)
        {
            yield return new Offset(s.Key, moves.LastDay.AddDays(1), Offsets.FundOut, FundTaken(s.Key));
        }
    }

    // ------------------------------------------------------------------ the move to the second company

    /// <summary>All the leave that is left on the last day goes along: what was carried over the year keeps its last day, the rest has none. Nothing stays behind and nothing is paid out.</summary>
    private void GoAlong(Story s, DateOnly lastDay, List<LeaveEntry> entries)
    {
        var along = new List<(string Type, decimal Days, DateOnly? Expires)>();
        foreach (var type in new[] { "ANNUAL", "CASUAL" })
        {
            var mine = entries.Where(e => e.Type == type && e.Year == lastDay.Year && e.On <= lastDay).ToList();
            var left = mine.Sum(e => e.Quantity);
            var used = -mine.Where(e => e.Kind == "usage").Sum(e => e.Quantity);
            foreach (var carried in mine.Where(e => e.Expires is not null).ToList())
            {
                var rest = Math.Max(0m, carried.Quantity - used);
                along.Add((type, rest, carried.Expires));
                left -= rest;
            }

            along.Add((type, left, null));
        }

        along.RemoveAll(a => a.Days == 0m);
        _alongLeave[s.Key] = along;
        entries.AddRange(along.Select(a => new LeaveEntry(s.Key, a.Type, lastDay.Year, lastDay, "transfer_out", -a.Days)));
    }
}
