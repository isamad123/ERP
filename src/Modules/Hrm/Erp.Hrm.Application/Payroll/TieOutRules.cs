using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The books a line of the tie-out compares (slice S1.83f, R-2384).</summary>
public static class TieOutSources
{
    public const string Payslips = "payslips";
    public const string Journal = "journal";
    public const string Payments = "payments";
    public const string Batches = "batches";
    public const string LoanBooks = "loan_books";
    public const string FundLedger = "fund_ledger";
    public const string Accruals = "accruals";
    public const string LeaveRequests = "leave_requests";
    public const string LeaveLedger = "leave_ledger";
}

/// <summary>The words of a line and of the month, from best to worst (R-2385).</summary>
public static class TieOutStatus
{
    /// <summary>The month has no figure to compare.</summary>
    public const string Nothing = "nothing";
    public const string Agrees = "agrees";
    public const string NotFinished = "not_finished";
    public const string Differs = "differs";

    private static readonly string[] Order = [Nothing, Agrees, NotFinished, Differs];

    public static string Worst(IEnumerable<string> words) => Order[words.Select(w => Array.IndexOf(Order, w)).DefaultIfEmpty(0).Max()];
}

/// <summary>What one book says about one place (a run, a batch, a person, a loan) in one currency; <see cref="Currency"/> null for days and hours of leave.</summary>
public sealed record TieOutEntry(string Source, Guid Place, string? Currency, decimal Amount);

/// <summary>What one book says in total.</summary>
public sealed record TieOutFigure(string Source, decimal Amount);

/// <summary>A place where the books of a line do not say the same: the most any of them says less the least.</summary>
public sealed record TieOutPlace(Guid Id, decimal Difference, bool Unfinished);

/// <summary>
/// One line of the tie-out. <see cref="PlaceKind"/> says what its places are (<c>run</c>, <c>batch</c>, <c>employee</c>, <c>loan</c>, or <c>total</c> when the books share no key finer than the month);
/// <see cref="Difference"/> is the sum of the gaps of every place, so two mistakes that cancel out are still seen; <see cref="PlaceCount"/> how many places have a gap (<see cref="Places"/> holds the first).
/// </summary>
public sealed record TieOutLine(string Code, string? Key, string PlaceKind, string? Currency, string Unit, IReadOnlyList<TieOutFigure> Figures, decimal? HeldBack, decimal Difference, string Status,
    IReadOnlyList<TieOutPlace> Places, int PlaceCount);

/// <summary>What a line is made from. <see cref="Unfinished"/> says of a gap (place, what each book says) whether work still to do explains it.</summary>
public sealed record TieOutQuestion(string Code, string? Key, string PlaceKind, string Unit, IReadOnlyList<string> Sources, IReadOnlyList<TieOutEntry> Entries,
    Func<Guid, IReadOnlyDictionary<string, decimal>, bool>? Unfinished = null, IReadOnlyList<TieOutEntry>? HeldBack = null);

/// <summary>
/// The monthly tie-out (slice S1.83f, FR-KRN-QAS-02, CR-202 part 2): the totals that must agree, compared place by place and exactly. Pure: the service hands in what each book says. No tolerance and
/// no rounding: every figure is stored with its own places.
/// </summary>
public static class TieOutRules
{
    /// <summary>The most places a line names (R-2386).</summary>
    public const int PlaceLimit = 50;

    public const string Money = "money";
    public const string Days = "days";
    public const string Hours = "hours";

    /// <summary>The lines of a question: one per currency, none when every book says nothing.</summary>
    public static IReadOnlyList<TieOutLine> Lines(TieOutQuestion q)
    {
        ArgumentNullException.ThrowIfNull(q);
        var held = q.HeldBack ?? [];
        var lines = new List<TieOutLine>();
        foreach (var currency in q.Entries.Concat(held).Select(e => e.Currency).Distinct().OrderBy(c => c, StringComparer.Ordinal))
        {
            var entries = q.Entries.Where(e => e.Currency == currency).ToList();
            var heldHere = held.Where(e => e.Currency == currency).ToList();
            var heldAt = heldHere.GroupBy(e => e.Place).ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
            var gaps = new List<TieOutPlace>();
            var any = false;
            foreach (var place in entries.GroupBy(e => e.Place))
            {
                var says = q.Sources.ToDictionary(s => s, s => place.Where(e => e.Source == s).Sum(e => e.Amount), StringComparer.Ordinal);
                any |= says.Values.Any(v => v != 0m);
                // What is held back is on the payslip and in no payment: the first book is measured without it.
                var measured = says.Select((s, i) => i == 0 ? s.Value - heldAt.GetValueOrDefault(place.Key) : s.Value).ToList();
                var gap = measured.Max() - measured.Min();
                if (gap != 0m)
                {
                    var open = says.ToDictionary(s => s.Key, s => s.Key == q.Sources[0] ? s.Value - heldAt.GetValueOrDefault(place.Key) : s.Value, StringComparer.Ordinal);
                    gaps.Add(new TieOutPlace(place.Key, gap, q.Unfinished?.Invoke(place.Key, open) ?? false));
                }
            }

            if (!any)
            {
                continue;
            }

            var status = gaps.Count == 0 ? TieOutStatus.Agrees : gaps.All(g => g.Unfinished) ? TieOutStatus.NotFinished : TieOutStatus.Differs;
            lines.Add(new TieOutLine(q.Code, q.Key, q.PlaceKind, currency, q.Unit, [.. q.Sources.Select(s => new TieOutFigure(s, entries.Where(e => e.Source == s).Sum(e => e.Amount)))],
                heldHere.Count == 0 ? null : heldHere.Sum(e => e.Amount), gaps.Sum(g => g.Difference), status,
                [.. gaps.OrderBy(g => g.Unfinished).ThenByDescending(g => g.Difference).ThenBy(g => g.Id).Take(PlaceLimit)], gaps.Count));
        }

        return lines;
    }
}

/// <summary>The export type of the tie-out and how a month is written (<c>yyyy-MM</c>).</summary>
public static class TieOutCodes
{
    public const string ExportType = "hrm.rpt_pay_tie_out";

    /// <summary>The first day of a month written <c>yyyy-MM</c>, or null.</summary>
    public static DateOnly? Month(string? text) =>
        DateOnly.TryParseExact(text + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var first) ? first : null;
}

/// <summary>The monthly tie-out page for payroll and finance (slice S1.83f, FR-KRN-QAS-02). Read only.</summary>
public interface IPayTieOutService
{
    /// <summary>The tie-out of a company's month (<c>yyyy-MM</c>), or the refusal; without the right to read every payslip of the company the answer says so and holds no figure (R-2383).</summary>
    Task<PeopleResult> MonthAsync(Guid companyId, string? month, CancellationToken cancellationToken);
}
