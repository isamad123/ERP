using System.Text.RegularExpressions;
using Erp.ArchitectureTests.Rules;

namespace Erp.ArchitectureTests;

/// <summary>
/// Rules of employee-relations cases checked on the source (slice S1.72a, "Rules and checks this slice must show"): no statutory timeline, notice period or penalty is
/// in the case code (a stage deadline is the case type's parameter, AS-4), and nothing in the case code applies a disciplinary or pay action (finding 6).
/// </summary>
[Trait("Requirement", "FR-HRM-ERL-02")]
public sealed partial class RelationsTests
{
    private static readonly string[] Folders =
    [
        Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Infrastructure", "Relations"),
        Path.Combine(RepositoryLayout.Src, "Modules", "Hrm", "Erp.Hrm.Application", "Relations"),
    ];

    private static IEnumerable<(string File, int Line, string Text)> CodeLines()
    {
        foreach (var file in Folders.SelectMany(f => Directory.GetFiles(f, "*.cs", SearchOption.AllDirectories)))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var text = lines[i].Trim();
                if (!text.StartsWith("//", StringComparison.Ordinal))
                {
                    yield return (Path.GetFileName(file), i + 1, text);
                }
            }
        }
    }

    [Fact]
    public void FR_HRM_ERL_02_AS_4_no_literal_day_count_is_in_the_case_stage_code()
    {
        var lines = CodeLines().ToList();
        Assert.NotEmpty(lines);

        // A day count is only ever a variable: the type's deadlineDays. Stepping one day at a time and the guard constants are not a timeline.
        var found = lines.Where(l => (LiteralDays().IsMatch(l.Text) || LiteralSpan().IsMatch(l.Text)) && !GuardConstant().IsMatch(l.Text)).Select(l => $"{l.File}:{l.Line}: {l.Text}").ToList();
        Assert.True(found.Count == 0, "A legal timeline is a stage parameter, never code (AS-4): " + string.Join(Environment.NewLine, found));
    }

    [Fact]
    public void FR_HRM_ERL_02_the_case_code_never_writes_an_employment_event_a_separation_pay_or_a_leave_record()
    {
        var found = CodeLines().Where(l => Applied().IsMatch(l.Text)).Select(l => $"{l.File}:{l.Line}: {l.Text}").ToList();
        Assert.True(found.Count == 0, "A case decision is never applied automatically (finding 6): " + string.Join(Environment.NewLine, found));
    }

    /// <summary><c>AddDays(5)</c>, <c>AddDays(-30)</c>: any literal other than stepping one day.</summary>
    [GeneratedRegex(@"AddDays\(\s*-?(?!1\s*\))\d+\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralDays();

    /// <summary><c>TimeSpan.FromDays(7)</c>, <c>deadlineDays = 14</c>, <c>DeadlineDays: 10</c>.</summary>
    [GeneratedRegex(@"FromDays\(\s*\d+|[Dd]eadlineDays\s*[:=]\s*\d+", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralSpan();

    /// <summary>A reviewed input limit (<c>MaxDeadlineDays</c>: a guard against typing errors, not a timeline).</summary>
    [GeneratedRegex(@"^public const int Max[A-Za-z]+ = \d+;$", RegexOptions.CultureInvariant)]
    private static partial Regex GuardConstant();

    /// <summary>Writing the records of another HR area: employment events, separations, pay inputs, salary holds, leave ledger entries.</summary>
    [GeneratedRegex(@"\b(EmploymentEvent|Separation|PayInput|SalaryHold|LeaveLedger(Entry)?|CompensationAssignment)\s*\{|Set<(EmploymentEvent|Separation|PayInput|SalaryHold|LeaveLedger|CompensationAssignment)>", RegexOptions.CultureInvariant)]
    private static partial Regex Applied();
}
