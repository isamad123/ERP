using System.Globalization;

namespace Erp.Hrm.Application.Payroll;

/// <summary>One line of a table as the checks see it, whatever it came from (typed by a person or read from a pack).</summary>
public sealed record TableLine(int Seq, decimal? Lower, decimal? Upper, decimal? Rate, string? Key, string? Currency);

/// <summary>
/// Something in a table that may be meant and may be a mistake: <paramref name="Code"/> says what, <paramref name="Value"/> where (amounts, or the line and its rate as a percentage): figures only, no word of
/// any language. The words are the server text <see cref="TextKey"/>.
/// </summary>
public sealed record TableWarning(string Code, string Value, int Seq)
{
    public string TextKey => "hrm.tax.table_warning." + Code;
}

/// <summary>
/// What the lines of a statutory table say about each other (gap part G24, R-3857; FR-HRM-PAY-17, -21). Two lines for the same amount are never right: which one counts would be chance. A gap between two
/// bands, amounts below the first or above the last band, and a rate above 1 can be meant, so they are only said. Whether a value is the law's is judged nowhere (AS-4).
/// </summary>
public static class StatutoryTableChecks
{
    public const string Gap = "gap";
    public const string BelowFirst = "below_first";
    public const string AboveLast = "above_last";
    public const string RateAboveOne = "rate_above_one";

    /// <summary>
    /// The first line in another currency than a line before it, or null (R-3913). Payroll reads a table as one of one currency and never looks at the currency of a single line: a line without one is in
    /// the table's, and a table of two is refused at every calculation.
    /// </summary>
    public static TableLine? SecondCurrency(IReadOnlyList<TableLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var first = lines.FirstOrDefault(l => l.Currency is not null)?.Currency;
        return lines.FirstOrDefault(l => l.Currency is not null && l.Currency != first);
    }

    /// <summary>The line that covers amounts an earlier line of the same key covers too, whatever is written as their currency (R-3913; an empty bound is open; the upper bound is not part of a band), or null.</summary>
    public static TableLine? Overlap(IReadOnlyList<TableLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        for (var i = 1; i < lines.Count; i++)
        {
            for (var j = 0; j < i; j++)
            {
                var (a, b) = (lines[i], lines[j]);
                if (a.Key == b.Key && (a.Lower is null || b.Upper is null || a.Lower < b.Upper) && (b.Lower is null || a.Upper is null || b.Lower < a.Upper))
                {
                    return a;
                }
            }
        }

        return null;
    }

    /// <summary>The warnings of a table without overlaps, in the order of its lines. Only a slab table is read by its bounds, so only there an amount can be without a line.</summary>
    public static IReadOnlyList<TableWarning> Warnings(string kind, IReadOnlyList<TableLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var found = new List<TableWarning>();
        if (kind == StatutoryTableValues.Slab)
        {
            foreach (var bands in lines.GroupBy(l => l.Key).Select(g => g.OrderBy(l => l.Lower ?? decimal.MinValue).ToList()))
            {
                var name = bands[0].Key is { } key ? key + ": " : string.Empty;
                if (bands[0].Lower is > 0m and var first)
                {
                    found.Add(new TableWarning(BelowFirst, name + Text(first), bands[0].Seq));
                }

                found.AddRange(bands.Zip(bands.Skip(1)).Where(p => p.First.Upper < p.Second.Lower)
                    .Select(p => new TableWarning(Gap, $"{name}{Text(p.First.Upper!.Value)} – {Text(p.Second.Lower!.Value)}", p.Second.Seq)));
                if (bands[^1].Upper is { } last)
                {
                    found.Add(new TableWarning(AboveLast, name + Text(last), bands[^1].Seq));
                }
            }
        }

        found.AddRange(lines.Where(l => l.Rate > 1m).Select(l => new TableWarning(RateAboveOne, $"{l.Seq}: {Percent(l.Rate!.Value)}", l.Seq)));
        return [.. found.OrderBy(w => w.Seq)];
    }

    /// <summary>One line as a person reads it, in figures only: the band, the fixed amount and the rate as a percentage.</summary>
    public static string Line(TaxTableRowInput row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var band = (row.LowerBound, row.UpperBound) switch
        {
            (null, null) => string.Empty,
            ({ } lower, null) => Text(lower) + " +: ",
            (null, { } upper) => "< " + Text(upper) + ": ",
            ({ } lower, { } upper) => $"{Text(lower)} – {Text(upper)}: ",
        };
        var value = string.Join(" + ", new[] { row.FixedAmount is { } amount ? Text(amount) + (row.CurrencyCode is { } currency ? " " + currency : string.Empty) : null, row.Rate is { } rate ? Percent(rate) : null }.OfType<string>());
        return $"{(row.Seq ?? 0).ToString(CultureInfo.InvariantCulture)}. {(row.Key is { } key ? key + ": " : string.Empty)}{band}{value}";
    }

    private static string Percent(decimal rate) => Text(rate * 100m) + "%";

    private static string Text(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}
