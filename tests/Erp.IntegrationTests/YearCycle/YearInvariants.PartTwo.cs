namespace Erp.IntegrationTests.YearCycle;

/// <summary>The checks of the second part (slice S1.83c): 10 (trips and cards) and 11 (the tie-out of <see cref="YearTieOut"/>).</summary>
internal sealed partial class YearInvariants
{
    /// <summary>Whether the script gives a check something to look at: without a trip or a card purchase in it, check 10 is not asked (R-2371).</summary>
    public static bool Asks(YearScript script, string id) => id != "10" || script.People.Any(p => p.Trips.Count > 0 || p.Claims.Any(c => c.Card is not null) || p.Treatments.Count > 0);

    private bool Asks(string id) => Asks(script, id);

    private static readonly string[] JournalWords = [Offsets.AdvancePaid, Offsets.AdvanceUsed, Offsets.AdvanceReturned, Offsets.Card, Offsets.LoanOut, Offsets.LoanIn, Offsets.FundOut, Offsets.FundIn];

    /// <summary>10: the advances' ledger entry by entry, what every claim still paid, each card purchase's fate, and the journal's own entries for them.</summary>
    private void TripsAndCards(MonthCheck c, YearFacts f)
    {
        MedicalClaims(c, f);
        var end = YearScript.MonthEnd(c.Month);
        foreach (var s in script.People.Where(p => p.Trips.Count > 0 || p.Claims.Count > 0))
        {
            static string Word(string kind) => kind switch { "paid" => Offsets.AdvancePaid, "applied" => Offsets.AdvanceUsed, "returned" => Offsets.AdvanceReturned, _ => kind };
            var mine = f.PartTwo.Advances.Where(a => a.Person == s.Key).Select(a => a with { Kind = Word(a.Kind) }).ToList();
            c.SameAll(book.AdvancesOf(s.Key).Where(a => In(a.On, c.Month)).GroupBy(a => (a.Key, a.On)).ToDictionary(g => g.Key, g => g.Sum(a => a.Amount)),
                mine.Where(a => In(a.On, c.Month)).GroupBy(a => (Key: a.Kind, a.On)).ToDictionary(g => g.Key, g => g.Sum(a => a.Amount)), k => (s.Key, $"{k.Key.Replace('_', ' ')} of {k.On:yyyy-MM-dd}"));
            c.Same(s.Key, "travel advance still open at the month's end", book.AdvanceOpen(s.Key, c.Month), mine.Where(a => a.On <= end).Sum(a => a.Kind == Offsets.AdvancePaid ? a.Amount : -a.Amount));

            var claims = book.ClaimsOf(c.Month).Where(x => x.Person == s.Key).ToList();
            var stored = f.PartTwo.Claims.Where(x => x.Person == s.Key && x.Month == c.Month).ToList();
            var paid = book.ClaimsPaid(s.Key, c.Month);
            c.Same(s.Key, "claims of the month", claims.Count, stored.Count);
            c.Same(s.Key, "claims approved", claims.Sum(x => x.Approved), stored.Sum(x => x.Approved));
            c.Same(s.Key, "claims: paid by the company to the card issuer", claims.Sum(x => x.ByCompany), stored.Sum(x => x.ByCompany));
            c.Same(s.Key, "claims: covered by the travel advance", claims.Sum(x => x.ByAdvance), stored.Sum(x => x.ByAdvance));
            c.Same(s.Key, "claims: paid to the person", paid.Sum(x => x.Left), f.Results.Where(r => r.Person == s.Key && r.Month == c.Month && !r.Reversed).SelectMany(r => r.Lines).Where(l => l.Part == Parts.Claim).Sum(l => l.Amount));
            foreach (var claim in f.PartTwo.Claims.Where(x => x.Person == s.Key && paid.Any(p => p.MadeIn == x.Month)))
            {
                c.Same(s.Key, "claim finished", "reimbursed", claim.Status);
            }

            foreach (var claim in s.Claims.Where(x => In(x.MadeOn, c.Month) && x.Card is not null && x.Card.StatementOn <= YearScript.PayrollOn(c.Month)))
            {
                var card = claim.Card!;
                var line = f.PartTwo.CardLines.Where(l => l.Person == s.Key && l.On == claim.MadeOn && l.Amount == card.Amount).ToList();
                c.Same(s.Key, $"card purchase of {claim.MadeOn:yyyy-MM-dd}", card.UndoneOn is null ? "matched in time" : "not matched", line.Count != 1 ? $"{line.Count} lines" : line[0].Match != "matched" ? "not matched" : line[0].TooLate ? "matched too late" : "matched in time");
            }
        }

        foreach (var claim in script.People.SelectMany(s => s.Claims.Where(x => x.Card is { } card && card.StatementOn > YearScript.PayrollOn(new DateOnly(x.MadeOn.Year, x.MadeOn.Month, 1)) && In(card.StatementOn, c.Month)).Select(x => (s.Key, Claim: x))))
        {
            var line = f.PartTwo.CardLines.Where(l => l.Person == claim.Key && l.On == claim.Claim.MadeOn).ToList();
            c.Same(claim.Key, $"card purchase of {claim.Claim.MadeOn:yyyy-MM-dd}, already paid to the person", "listed, no money moved", line.Count == 1 && line[0].TooLate ? "listed, no money moved" : "not listed");
        }

        // The journal's own entries for these movements, word by word: once each, with the right amount.
        var live = f.Events.GroupBy(e => (e.Source, e.SourceId)).Select(g => g.OrderBy(e => e.Version).Last()).Where(e => In(e.On, c.Month));
        c.SameAll(book.OffsetsOf(c.Month).GroupBy(o => o.Key).ToDictionary(g => g.Key, g => g.Sum(o => o.Amount)),
            live.SelectMany(e => e.Facts).Where(x => JournalWords.Contains(x.Key)).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Amount)), k => ("the company", "journal: " + k.Replace('_', ' ')));
        // The same entry by entry: one and the one that takes it back would otherwise be missed together, for they add up to nothing (R-2442).
        static Dictionary<(string Key, decimal Amount), decimal> Each(IEnumerable<(string Key, decimal Amount)> entries) => entries.GroupBy(e => e).ToDictionary(g => g.Key, g => (decimal)g.Count());
        c.SameAll(Each(book.OffsetsOf(c.Month).Select(o => (o.Key, o.Amount))), Each(live.SelectMany(e => e.Facts).Where(x => JournalWords.Contains(x.Key) && x.Amount != 0m).Select(x => (x.Key, x.Amount))),
            k => ("the company", $"journal: entries {k.Key.Replace('_', ' ')} of {MonthCheck.Text(k.Amount)}"));
        c.Figures.Add($"travel advances still open {MonthCheck.Text(script.People.Sum(s => book.AdvanceOpen(s.Key, c.Month)))}");
    }

    /// <summary>11: every row of the month's tie-out table: each book that knows an amount says the same as the first.</summary>
    private static void TieOut(MonthCheck c, YearFacts f, YearFiles files)
    {
        foreach (var row in YearTieOut.Of(c.Month, f, files))
        {
            foreach (var (book, amount) in row.Amounts.Skip(1))
            {
                c.Same("the company", $"tie-out, {row.What}: {row.Amounts[0].Book} and {book}", row.Amounts[0].Amount, amount);
            }

            c.TieOut.Add(row);
        }
    }

    /// <summary>The figures of the second part in the fingerprint of check 9.</summary>
    private static IEnumerable<string> PartTwoFigures(YearFacts f)
    {
        static string N(decimal v) => v.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
        static string D(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return
        [
            .. f.PartTwo.Advances.Select(a => $"{D(a.On)}|{a.Person}|travel advance {a.Kind}|{N(a.Amount)}"),
            .. f.PartTwo.Claims.Select(k => $"{D(k.Month)}|{k.Person}|claim {k.Status} {k.Payment}|{N(k.Approved)}|{N(k.ByCompany)}|{N(k.ByAdvance)}"),
            .. f.PartTwo.Treatments.Select(k => $"{D(k.On)}|{k.Person}|medical claim {k.Way} {k.Status} {k.Payment}|{N(k.Billed)}|{N(k.Approved)}"),
            .. f.PartTwo.CardLines.Select(l => $"{D(l.On)}|{l.Person}|card line {l.PaidBy} {l.Match} {(l.TooLate ? "too late" : "in time")}|{N(l.Amount)}"),
            .. f.PartTwo.Holds.Select(h => $"{D(h.Month)}|{h.Person}|salary held {h.Status}|"),
            .. f.PartTwo.Rates.Select(r => $"{D(r.Month)}|the company|exchange rate{(r.Replaced ? " replaced" : string.Empty)}|{r.Rate.ToString("0.0000000000", System.Globalization.CultureInfo.InvariantCulture)}"),
        ];
    }
}
