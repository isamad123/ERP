using System.Globalization;
using System.Net;
using System.Text;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>What the whole suite found: the checks of every month, which findings are new, and the fingerprint of the results.</summary>
internal sealed class YearOutcome
{
    public required YearScript Script { get; init; }

    /// <summary>The second company's people, or null when there is none.</summary>
    public YearScript? Second { get; set; }

    public List<MonthCheck> Checks { get; } = [];

    /// <summary>The closed months asked again after the last one (<see cref="YearInvariants.Again"/>).</summary>
    public List<MonthCheck> Again { get; } = [];

    /// <summary>The closed months' second answers: a difference that was not there on the month's own day is new, whatever its cause.</summary>
    public void AddAgain(IReadOnlyList<MonthCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        Again.AddRange(checks);
        var known = New.Concat(Reported.Select(r => r.Finding)).ToHashSet();
        New.AddRange(checks.SelectMany(c => c.Findings).Where(f => !known.Contains(f)));
    }

    /// <summary>Findings no reported defect explains to the last figure: each is a failure somebody must look at.</summary>
    public List<Finding> New { get; } = [];

    /// <summary>The reported defects that are still open; a test puts its own here.</summary>
    public IReadOnlyList<ReportedDefect> Open { get; init; } = [.. YearDefects.All.Where(d => d.Corrected is null)];

    /// <summary>Findings that are exactly an open defect, still wrong and still shown.</summary>
    public List<(ReportedDefect Defect, Finding Finding)> Reported { get; } = [];

    /// <summary>What the product's own tie-out page said after each month (S1.83g).</summary>
    public List<TieOutPageAnswer> Pages { get; } = [];

    public string? Hash { get; set; }

    public string? SecondHash { get; set; }

    /// <summary>Why the simulation could not go on, or null when it reached its end.</summary>
    public string? Stopped { get; set; }

    public TimeSpan Took { get; set; }

    /// <summary>Whether figures a defect made wrong were looked at in this run.</summary>
    public bool LookedAt(ReportedDefect defect) => Checks.Any(c => c.Looked.Any(l => defect.Covers(new Finding(c.Id, c.Month, l.Person, l.Figure, string.Empty, string.Empty))));

    /// <summary>The figures of a defect that are wrong in this run, whichever way they are counted.</summary>
    public IReadOnlyList<Finding> Wrong(ReportedDefect defect) => [.. New.Concat(Reported.Select(r => r.Finding)).Where(defect.Covers)];

    /// <summary>
    /// The checks of one month: every difference from the right book, told apart as reported or new. A difference is "reported" only when the as-built checks, whose book repeats the
    /// reported defects on purpose, have no difference at the same figure: the stored figure is then exactly what the defect makes of it.
    /// </summary>
    public void Add(IReadOnlyList<MonthCheck> right, IReadOnlyList<MonthCheck> asBuilt)
    {
        ArgumentNullException.ThrowIfNull(right);
        ArgumentNullException.ThrowIfNull(asBuilt);
        var unexplained = asBuilt.SelectMany(c => c.Findings).Select(f => (f.Invariant, f.Month, f.Person, f.Figure)).ToHashSet();
        Checks.AddRange(right);
        foreach (var finding in right.SelectMany(c => c.Findings))
        {
            if (!unexplained.Contains((finding.Invariant, finding.Month, finding.Person, finding.Figure)) && Open.FirstOrDefault(d => d.Covers(finding)) is { } defect)
            {
                Reported.Add((defect, finding));
            }
            else
            {
                New.Add(finding);
            }
        }
    }
}

/// <summary>
/// The report for the product owner (R-2118): one page that opens in any browser, and the same in Markdown. The answer first, then what is wrong in plain words, then a table of every
/// month and check, then each month with its figures, and at the end what the suite does and does not look at.
/// </summary>
internal static partial class YearReport
{
    private const int Shown = 200;

    public static async Task WriteAsync(YearOutcome o, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var blocks = Build(o);
        await File.WriteAllTextAsync(Path.Combine(folder, "year-cycle-report.html"), Html(blocks), ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "year-cycle-report.md"), Markdown(blocks), ct);
    }

    /// <summary>A piece of the report: a heading (level 1 to 3), a paragraph, a list or a table. A cell that starts with a state word is coloured.</summary>
    private sealed record Block(string Kind, string Text, IReadOnlyList<IReadOnlyList<string>>? Rows = null, string? State = null);

    private const string Pass = "PASS";
    private const string Known = "DEFECT";
    private const string Start = "START";
    private const string Fail = "FAIL";

    private static string N(int v) => v.ToString("#,##0", CultureInfo.InvariantCulture);

    private static string State(int fresh, int reported, int compared) => fresh > 0 ? Fail : reported > 0 ? Known : compared == 0 ? Start : Pass;

    private static List<Block> Build(YearOutcome o)
    {
        var months = o.Checks.Select(c => c.Month).Distinct().Order().ToList();
        var compared = o.Checks.Sum(c => c.Compared);
        var state = o.Stopped is not null || o.New.Count > 0 ? Fail : o.Reported.Count > 0 ? Known : Pass;
        int Fresh(string id, DateOnly? month = null) => o.New.Count(f => f.Invariant == id && (month is null || f.Month == month));
        int Old(string id, DateOnly? month = null) => o.Reported.Count(f => f.Finding.Invariant == id && (month is null || f.Finding.Month == month));
        List<Block> b =
        [
            new("h1", "Year simulation report"),
            new("lead", state switch
            {
                Pass => $"Everything agrees. {N(compared)} figures were checked over {months.Count} months and none is wrong.",
                Known => $"Nothing new is wrong. {N(compared)} figures were checked over {months.Count} months. {N(o.Reported.Count)} of them are wrong because of {(o.Reported.Select(r => r.Defect.Id).Distinct().Count() is var n && n == 1 ? "one product defect that is" : N(n) + " product defects that are")} already reported and still open.",
                _ => o.Stopped is { } why
                    ? $"The simulation could not finish: {why}"
                    : $"Something new is wrong. {N(compared)} figures were checked over {months.Count} months and {N(o.New.Count)} do not agree, beside {N(o.Reported.Count)} already reported.",
            }, State: state),
            new("p", $"A small invented company of {o.Script.People.Count} people {(o.Second is { } there ? $"and a second company of the same owner with {there.People.Count} people are" : "is")} run through {o.Script.Months.Count} months ({YearScript.Name(o.Script.Months[0])} to {YearScript.Name(o.Script.Months[^1])}) in the real system: hiring, raises, leave, loans, claims, payroll, bank files, journals, tax certificates and year ends. After every month each figure is compared with what a person working by hand would write down. All names, rates and rules are invented."),
        ];

        if (o.New.Count > 0)
        {
            b.Add(new("h2", "New differences: somebody must look at these"));
            b.Add(Differences(o.New));
        }

        if (o.Reported.Count > 0)
        {
            b.Add(new("h2", "Reported defects still open"));
            b.Add(new("p", "These were found by this suite. The figures below stay wrong until the product is corrected; the report shows them every time."));
            foreach (var g in o.Reported.GroupBy(r => r.Defect.Id).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var defect = g.First().Defect;
                b.Add(new("h3", $"{defect.Id}. {defect.Title}"));
                b.Add(new("p", defect.What));
                b.Add(new("p", "Proposed correction: " + defect.Proposal));
                b.Add(Differences([.. g.Select(r => r.Finding).Take(6)]));
                if (g.Count() > 6)
                {
                    b.Add(new("p", $"and {N(g.Count() - 6)} more figures of the same defect."));
                }
            }
        }

        if (YearDefects.All.Where(d => d.Corrected is not null).ToList() is { Count: > 0 } corrected)
        {
            b.Add(new("h2", "Found by this suite and corrected since"));
            b.Add(new("p", "The figures of these are checked in every run. If one is wrong again, it stands above as a new difference."));
            b.Add(new("table", string.Empty,
            [
                ["Id", "What was wrong", "Ruling", "Now"],
                .. corrected.Select(d => (IReadOnlyList<string>)[d.Id, d.Title, d.Corrected!, o.Wrong(d).Count > 0 ? Fail : o.LookedAt(d) ? Pass : "NOT CHECKED"]),
            ]));
        }

        b.Add(new("h2", "Every month and every check"));
        b.Add(new("p", $"{Pass}: every figure agrees. {Known}: some figures are wrong, all of them because of the reported defects above. {Fail}: a new difference. {Start}: the first fingerprints were taken, there is nothing to compare them with yet. The number is how many figures were compared."));
        var ids = YearInvariants.All.Select(a => a.Id).Where(id => id != "9").ToList();
        b.Add(new("table", string.Empty,
        [
            ["Month", .. ids.Select(id => "Check " + id)],
            .. months.Select(m => (IReadOnlyList<string>)[YearScript.Name(m), .. ids.Select(id => o.Checks.SingleOrDefault(c => c.Id == id && c.Month == m) is { } c ? $"{State(Fresh(id, m), Old(id, m), c.Compared)} {N(c.Compared)}" : string.Empty)]),
        ]));

        b.AddRange(TieOutOfTheYear(o, months));
        b.Add(new("h2", "The closed months, asked again at the end"));
        b.Add(new("p", "After the last month every month before it is asked once more, with the books as they are then: it finds what somebody added to a month after it was closed. A difference found here stands above under its month. Check 3 is not asked again, because it reads what a loan owes today; check 8 looks at every closed month each time."));
        b.Add(new("table", string.Empty,
        [
            ["Check", "Months", "Figures compared again", "Different"],
            .. YearInvariants.AskedAgain.Select(id => o.Again.Where(c => c.Id == id).ToList()).Where(g => g.Count > 0).Select(g => (IReadOnlyList<string>)[g[0].Id, N(g.Count), N(g.Sum(c => c.Compared)), N(g.Sum(c => c.Findings.Count))]),
        ]));

        b.Add(new("h2", "What the checks ask"));
        b.Add(new("table", string.Empty,
        [
            ["Check", "Question", "Result", "Figures", "Where the right figure comes from", "Would find", "Would not find"],
            .. YearInvariants.All.Select(a => (IReadOnlyList<string>)
            [
                a.Id, a.Question, a.Id == "9" ? Twice(o) : State(Fresh(a.Id), Old(a.Id), 1), a.Id == "9" && o.SecondHash is null ? "0" : N(o.Checks.Where(c => c.Id == a.Id).Sum(c => c.Compared)), a.Oracle, a.Catches, a.Misses,
            ]),
        ]));

        b.Add(new("h2", "Month by month"));
        foreach (var m in months)
        {
            b.Add(new("h3", YearScript.Name(m)));
            b.Add(new("table", string.Empty,
            [
                ["Check", "Question", "Result", "Figures compared", "Different", "The month in figures"],
                .. o.Checks.Where(c => c.Month == m && c.Id != "9").Select(c => (IReadOnlyList<string>)
                [
                    c.Id, YearInvariants.All.Single(a => a.Id == c.Id).Question, State(Fresh(c.Id, m), Old(c.Id, m), c.Compared), N(c.Compared), N(c.Findings.Count), string.Join("; ", c.Figures),
                ]),
            ]));
            b.AddRange(TieOutOf(o, m));
        }

        b.Add(new("h2", "Who is in the simulation"));
        b.Add(new("table", string.Empty, [["Person", "Story"], .. o.Script.People.Concat(o.Second?.People.Select(p => p with { Key = p.Key + MonthCheck.Second }) ?? []).Select(p => (IReadOnlyList<string>)[p.Key, p.Says])]));
        b.Add(new("h2", "Not covered"));
        b.Add(new("p", "Not in the simulation yet:"));
        b.Add(new("list", string.Empty, [.. YearScript.Later.Select(l => (IReadOnlyList<string>)[$"{l.What} ({l.WaitsFor})"])]));
        b.Add(new("p", "Not looked at by this suite:"));
        b.Add(new("list", string.Empty, [.. YearScript.NotCovered.Select(l => (IReadOnlyList<string>)[l])]));
        b.Add(new("h2", "For the technician"));
        b.Add(new("list", string.Empty,
        [
            [$"Seed of the invented people: {o.Script.Seed}"], [$"Fingerprint of all results: {o.Hash ?? "none"}"], [$"Fingerprint of the second run: {o.SecondHash ?? "no second run"}"],
            [$"Time taken: {o.Took.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture)} minutes"], ["How it works and how to run it: docs/slices/S1.83-year-simulation.md"],
        ]));
        return b;
    }

    private static string Twice(YearOutcome o) => o.SecondHash is null ? "NOT RUN" : o.New.Any(f => f.Invariant == "9") || o.Hash != o.SecondHash ? Fail : Pass;

    private static Block Differences(List<Finding> findings) => new("table", string.Empty,
    [
        ["Check", "Month", "Whose", "Figure", "Must be", "Is"],
        .. findings.Take(Shown).Select(f => (IReadOnlyList<string>)[f.Invariant, YearScript.Name(f.Month), f.Person, f.Figure, f.Expected, f.Actual]),
        .. findings.Count > Shown ? [(IReadOnlyList<string>)["", "", "", $"and {N(findings.Count - Shown)} more", "", ""]] : Array.Empty<IReadOnlyList<string>>(),
    ]);

    // ------------------------------------------------------------------ the two forms

    private static string Markdown(List<Block> blocks)
    {
        static string Cell(string s) => s.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        var t = new StringBuilder();
        foreach (var b in blocks)
        {
            switch (b.Kind)
            {
                case "h1" or "h2" or "h3":
                    t.Append('#', b.Kind[1] - '0').Append(' ').Append(b.Text).Append("\n\n");
                    break;
                case "table":
                    t.Append("| ").AppendJoin(" | ", b.Rows![0].Select(Cell)).Append(" |\n|").Insert(t.Length, "---|", b.Rows[0].Count).Append('\n');
                    foreach (var row in b.Rows.Skip(1))
                    {
                        t.Append("| ").AppendJoin(" | ", row.Select(Cell)).Append(" |\n");
                    }

                    t.Append('\n');
                    break;
                case "list":
                    foreach (var row in b.Rows!)
                    {
                        t.Append("- ").Append(row[0]).Append('\n');
                    }

                    t.Append('\n');
                    break;
                default:
                    t.Append(b.State is { } state ? $"**{state}.** {b.Text}" : b.Text).Append("\n\n");
                    break;
            }
        }

        return t.ToString();
    }

    private static string Html(List<Block> blocks)
    {
        var t = new StringBuilder("""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Year simulation report</title>
            <style>
            :root { color-scheme: light dark; --ink: #1d2430; --soft: #586174; --line: #d5dae3; --page: #ffffff; --head: #f2f4f8; --pass: #1b7a43; --known: #8a5a00; --fail: #b3261e; }
            @media (prefers-color-scheme: dark) { :root { --ink: #e8ebf1; --soft: #a5adbd; --line: #3a4252; --page: #161a22; --head: #212733; --pass: #6fd198; --known: #f0b95a; --fail: #ff8f86; } }
            body { font: 16px/1.5 system-ui, sans-serif; color: var(--ink); background: var(--page); margin: 0 auto; max-width: 76rem; padding: 2rem 1rem 4rem; }
            h1 { font-size: 1.8rem; margin: 0 0 1rem; } h2 { font-size: 1.3rem; margin: 2.5rem 0 .5rem; } h3 { font-size: 1.05rem; margin: 1.5rem 0 .5rem; }
            p, li { max-width: 48rem; }
            .lead { font-size: 1.15rem; border-inline-start: .35rem solid var(--soft); padding: .5rem 1rem; }
            .lead.pass { border-color: var(--pass); } .lead.defect { border-color: var(--known); } .lead.fail { border-color: var(--fail); }
            .scroll { overflow-x: auto; margin: .5rem 0 1rem; } table { border-collapse: collapse; font-size: .9rem; font-variant-numeric: tabular-nums; }
            th, td { border: 1px solid var(--line); padding: .35rem .6rem; text-align: start; vertical-align: top; } th { background: var(--head); }
            b.pass { color: var(--pass); } b.defect { color: var(--known); } b.fail { color: var(--fail); }
            </style></head><body>

            """);
        static string E(string s) => WebUtility.HtmlEncode(s);
        static string Cell(string s)
        {
            foreach (var state in new[] { Pass, Known, Fail })
            {
                if (s == state || s.StartsWith(state + " ", StringComparison.Ordinal))
                {
                    return $"<b class=\"{state.ToLowerInvariant()}\">{state}</b>{E(s[state.Length..])}";
                }
            }

            return E(s);
        }

        foreach (var b in blocks)
        {
            switch (b.Kind)
            {
                case "h1" or "h2" or "h3":
                    t.Append(CultureInfo.InvariantCulture, $"<{b.Kind}>{E(b.Text)}</{b.Kind}>\n");
                    break;
                case "table":
                    t.Append("<div class=\"scroll\" tabindex=\"0\"><table><thead><tr>").AppendJoin(string.Empty, b.Rows![0].Select(c => $"<th scope=\"col\">{E(c)}</th>")).Append("</tr></thead><tbody>\n");
                    foreach (var row in b.Rows.Skip(1))
                    {
                        t.Append("<tr>").AppendJoin(string.Empty, row.Select(c => $"<td>{Cell(c)}</td>")).Append("</tr>\n");
                    }

                    t.Append("</tbody></table></div>\n");
                    break;
                case "list":
                    t.Append("<ul>").AppendJoin(string.Empty, b.Rows!.Select(r => $"<li>{E(r[0])}</li>")).Append("</ul>\n");
                    break;
                default:
                    t.Append(b.State is { } state ? $"<p class=\"lead {state.ToLowerInvariant()}\"><b class=\"{state.ToLowerInvariant()}\">{state}.</b> {E(b.Text)}</p>\n" : $"<p>{E(b.Text)}</p>\n");
                    break;
            }
        }

        return t.Append("</body></html>\n").ToString();
    }
}

/// <summary>The word of the product's tie-out page for one company and month, how many lines it had, the lines that do not agree, and the codes of all.</summary>
internal sealed record TieOutPageAnswer(string Company, DateOnly Month, string Status, int Lines, IReadOnlyList<string> Wrong, IReadOnlyList<string> Codes);
