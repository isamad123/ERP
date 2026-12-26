using System.Text.RegularExpressions;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// The year simulation in the normal suite (R-2119): two months and a few people through the same simulator, invariants and proofs, so the nightly suite cannot rot unnoticed; and the
/// checks of the book that need no database.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class YearCycleSmallTests(TenancyFixture fx)
{
    [Fact]
    public async Task FR_KRN_QAS_01_two_months_agree_and_every_invariant_can_fail()
    {
        await using var run = await YearRun.CompleteAsync(fx, YearScript.Small("s183"), "ycs", check: true);
        Assert.True(run.Failure is null, run.Failure?.ToString());
        Assert.Equal(22, run.Outcome.Checks.Count); // eleven invariants after each of two months; there is no trip in the small script for check 10
        Assert.Equal(YearInvariants.AskedAgain.Where(id => YearInvariants.Asks(run.Outcome.Script, id)), run.Outcome.Again.Select(c => c.Id)); // and the first month once more at the end
        Assert.True(run.Outcome.New.Count == 0 && run.Outcome.Reported.Count == 0, string.Join(Environment.NewLine, run.Outcome.New.Concat(run.Outcome.Reported.Select(r => r.Finding)).Take(40)));
        foreach (var proof in YearProofs.OfTwoMonths)
        {
            await YearProofs.HoldsAsync(fx, run.Company, run.Invariants, run.Files, run.Facts, proof);
        }

        // S1.83f (FR-KRN-QAS-02): the product's own tie-out page agrees, and names each of its books when that book is made wrong.
        Assert.All(run.Outcome.Pages, p => Assert.Equal("agrees", p.Status));
        await YearPageProofs.HoldAsync(fx, run.Company);
        await YearPageProofs.OnlyForWhoSeesEverythingAsync(run.Company);
        await YearPageProofs.TheFileSaysTheSameAsync(fx, run.Company);

        Assert.Equal(YearInvariants.All.Select(a => a.Id).Where(id => id != "9" && YearInvariants.Asks(run.Outcome.Script, id)).Order(StringComparer.Ordinal), YearProofs.OfTwoMonths.Select(p => p.Invariant).Distinct().Order(StringComparer.Ordinal));
    }

    /// <summary>R-2113: rows that are not there are not a pass. With nothing stored every invariant reports something, for the first month already.</summary>
    [Fact]
    public void FR_KRN_QAS_01_an_empty_database_passes_no_invariant()
    {
        var script = YearScript.Small("s183");
        var checks = new YearInvariants(script, new YearBook(script), _ => throw new InvalidOperationException("no result to work out")).After(script.Months[^1], YearFacts.Nothing, new YearFiles());
        Assert.Equal(11, checks.Count);
        Assert.All(checks, c => Assert.NotEmpty(c.Findings));
    }

    /// <summary>R-2128: a wrong figure where a reported defect is known counts as reported only when it is exactly what the defect makes of it; one unit more is a new difference.</summary>
    [Fact]
    public void FR_KRN_QAS_01_a_new_difference_cannot_hide_behind_a_reported_one()
    {
        var script = YearScript.Full("s183");
        var june = YearScript.Day(2032, 6, 1);
        const string figure = "tax certificate 2031: tax deducted";
        var right = new YearBook(script).Certificate("BONUS", 2031).Tax;
        var wrong = right + 6_000m; // the tax of the bonus run counted twice, as D5 did before it was corrected
        var open = YearDefects.All.Single(d => d.Id == "D5") with { Corrected = null };
        YearOutcome With(string person, decimal stored)
        {
            var outcome = new YearOutcome { Script = script, Open = [open] };
            MonthCheck Against(decimal expected)
            {
                var check = new MonthCheck("5", june);
                check.Same(person, figure, expected, stored);
                return check;
            }

            outcome.Add([Against(right)], [Against(wrong)]);
            return outcome;
        }

        var reported = With("BONUS", wrong);
        Assert.Equal("D5", Assert.Single(reported.Reported).Defect.Id);
        Assert.Empty(reported.New);
        Assert.Empty(With("BONUS", wrong + 1m).Reported);
        Assert.Single(With("BONUS", wrong + 1m).New);
        Assert.Single(With("STEADY", wrong).New); // no reported defect is about this person
        Assert.Empty(With("BONUS", right).Wrong(open)); // corrected: nothing left
        Assert.True(With("BONUS", right).LookedAt(open));
        Assert.False(With("STEADY", right).LookedAt(open));
    }

    /// <summary>A corrected defect that comes back is a new difference, and its own case names it.</summary>
    [Fact]
    public void FR_KRN_QAS_01_a_corrected_defect_that_comes_back_is_a_new_difference()
    {
        var outcome = new YearOutcome { Script = YearScript.Full("s183") };
        Assert.All(outcome.Open, d => Assert.Null(d.Corrected));
        var check = new MonthCheck("5", YearScript.Day(2032, 6, 1));
        check.Same("BONUS", "tax certificate 2031: tax deducted", 1m, 2m);
        outcome.Add([check], [check]);
        Assert.Empty(outcome.Reported);
        Assert.Single(outcome.New);
        Assert.Single(outcome.Wrong(YearDefects.All.Single(d => d.Id == "D5")));
    }

    /// <summary>R-2118: a simulation that stopped still leaves a report, and its first line says so.</summary>
    [Fact]
    public async Task FR_KRN_QAS_01_a_run_that_stopped_says_so_at_the_top_of_the_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("year-report").FullName;
        try
        {
            await YearReport.WriteAsync(new YearOutcome { Script = YearScript.Small("s183"), Stopped = "TEST the lock was refused <b>" }, folder, ct);
            Assert.Contains("**FAIL.** The simulation could not finish: TEST the lock was refused <b>", await File.ReadAllTextAsync(Path.Combine(folder, "year-cycle-report.md"), ct), StringComparison.Ordinal);
            Assert.Contains("TEST the lock was refused &lt;b&gt;", await File.ReadAllTextAsync(Path.Combine(folder, "year-cycle-report.html"), ct), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>R-2112: the book and the script name no type of the product, so a wrong formula of the product cannot repeat in them.</summary>
    [Fact]
    public void FR_KRN_QAS_01_the_book_uses_no_product_code()
    {
        var pages = Directory.GetFiles(Path.Combine(Root(), "tests", "Erp.IntegrationTests", "YearCycle"), "Year*.cs").Where(p => Path.GetFileName(p).Split('.')[0] is "YearBook" or "YearScript").ToList();
        Assert.True(pages.Count >= 5, "every part of the book and the script is looked at");
        foreach (var file in pages)
        {
            var text = File.ReadAllText(file);
            Assert.Equal(["Erp.IntegrationTests.YearCycle"], ProductName().Matches(text).Select(m => m.Value).Distinct());
        }

        // Nor could it by a short name: its types come from this namespace and the base library only.
        var used = typeof(YearBook).GetMethods(All).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)).Concat(typeof(YearBook).GetFields(All).Select(f => f.FieldType)).SelectMany(Parts);
        Assert.All(used, t => Assert.True(t.Namespace == typeof(YearBook).Namespace || t.Assembly == typeof(object).Assembly || t.Namespace!.StartsWith("System", StringComparison.Ordinal), t.FullName));
        static IEnumerable<Type> Parts(Type t) => t.IsGenericParameter ? [] : t.GetGenericArguments().SelectMany(Parts).Append(t);
    }

    private const System.Reflection.BindingFlags All = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;

    /// <summary>The repository above the test's own folder. Never the path of the source file as the compiler saw it: a CI build replaces it (R-2240).</summary>
    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Erp.sln")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new DirectoryNotFoundException("Erp.sln not found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"\bErp\.[\w.]+")]
    private static partial Regex ProductName();

    /// <summary>Figures of the book worked out by hand on paper from the script and the TEST rules.</summary>
    [Fact]
    public void FR_KRN_QAS_01_the_book_agrees_with_figures_worked_by_hand()
    {
        var book = new YearBook(YearScript.Full("s183"));
        Slip Of(string person, int year, int month, string run = Runs.Regular) => book.Slips.Single(s => s.Person == person && s.Month == YearScript.Day(year, month, 1) && s.Run == run && !s.Reversed);

        // The table: 600,000 free; the next 600,000 at 5 percent = 30,000; above it 15 percent (20 percent from the second year).
        Assert.Equal(0m, YearBook.YearTax(600_000m, 2031));
        Assert.Equal(30_000m, YearBook.YearTax(1_200_000m, 2031));
        Assert.Equal(75_000m, YearBook.YearTax(1_500_000m, 2031));
        Assert.Equal(90_000m, YearBook.YearTax(1_500_000m, 2032));

        // STEADY: 100,000 + 40 percent house = 140,000 a month, 1,680,000 a year; tax 30,000 + 15 percent of 480,000 = 102,000, 8,500 a month. Fund 10,000, social 1 percent of at most 60,000.
        var steady = Of("STEADY", 2031, 7);
        Assert.Equal(141_500m, steady.Gross);
        Assert.Equal(8_500m, steady.Of(Parts.Tax));
        Assert.Equal(141_500m - 100m - 10_000m - 600m - 8_500m, steady.Net);

        // Its flat loan: 60,000 over twelve months at 12 percent = 7,200 interest: 5,000 + 600 a month from August.
        Assert.Equal(5_600m, Of("STEADY", 2031, 8).Of(Parts.Loan));
        Assert.Equal(55_000m, book.OwedAfter("STEADY", YearScript.Day(2031, 8, 1)));

        // JOINER, 16 September: 15 of 30 days. UNPAID, August: three of 31 days not paid.
        Assert.Equal(35_000.03m, Of("JOINER", 2031, 9).Of(Parts.Basic)); // half of 70,000.05 is 35,000.025, an exact half: rounded up (R-2249)
        Assert.Equal(67_741.94m, Of("UNPAID", 2031, 8).Of(Parts.Basic));

        // RAISE: 6,000 more from November, entered in January: December's payslip was made on 6 January and the raise entered on the 12th, so two months of 6,000 and 2,400 house are arrears of January's.
        Assert.Equal(12_000m, Of("RAISE", 2032, 1).Lines.Where(l => l.Key.Part == Parts.Basic && l.Key.For is not null).Sum(l => l.Value));
        Assert.Equal(4_800m, Of("RAISE", 2032, 1).Lines.Where(l => l.Key.Part == Parts.House && l.Key.For is not null).Sum(l => l.Value));

        // CLOCK: a tenth of 52,000.05 is 5,200.005, an exact half: 5,200.01 by the TEST rule, for both shares, every month (R-2245).
        Assert.All(book.Slips.Where(s => s.Person == "CLOCK"), s => Assert.Equal((5_200.01m, 5_200.01m), (s.Of(Parts.FundEmployee), s.Of(Parts.FundEmployer))));

        // LEAVE is the eleventh of the full script, the twelfth is paid in two parts: 60 percent of the net and the rest, each into an account of their own.
        var clock = book.TransfersOf(YearScript.First).Where(t => t.Person == "CLOCK").ToList();
        var net = Of("CLOCK", 2031, 7).Net;
        Assert.Equal([Math.Round(net * 0.6m, 2, MidpointRounding.AwayFromZero), net - Math.Round(net * 0.6m, 2, MidpointRounding.AwayFromZero)], clock.Select(t => t.Amount));
        Assert.Equal(2, clock.Select(t => t.Where).Distinct().Count());

        // MOVER's January, when they moved on the 16th, goes whole to the new department; December to the old one. HELD's September salary is paid in October.
        Assert.Equal((Units.Main, Units.Other), (book.UnitOf("MOVER", YearScript.Day(2031, 12, 1)), book.UnitOf("MOVER", YearScript.Day(2032, 1, 1))));
        Assert.Equal(YearScript.Day(2031, 10, 1), book.PaidIn("HELD", YearScript.Day(2031, 9, 1), Runs.Regular, reversed: false));
        Assert.Null(book.PaidIn("HELD", YearScript.Day(2032, 3, 1), Runs.Regular, reversed: false));

        // LEAVER-MID: 1 February 2028 to 14 March 2032 is four whole years: four basics; 23 days' notice given of 30: seven days of 2,000 back; three days of leave at 2,000; the loan's rest: three of ten taken.
        var leaver = Of("LEAVER-MID", 2032, 3, Runs.Settlement);
        Assert.Equal(240_000m, leaver.Of(Parts.Gratuity));
        Assert.Equal(14_000m, leaver.Of(Parts.NoticeRecovery));
        Assert.Equal(6_000m, leaver.Of(Parts.LeaverLeave));
        Assert.Equal(28_000m, leaver.Of(Parts.LeaverLoan));
    }

    [Fact]
    public void FR_KRN_QAS_01_another_seed_gives_other_people_and_the_same_seed_the_same()
    {
        static string Crowd(string seed) => string.Join(';', YearScript.Full(seed).People.Where(p => p.Key.StartsWith("CROWD", StringComparison.Ordinal)).Select(p => $"{p.Joined:yyyy-MM-dd} {p.Pay[0].Basic} {p.Leave[0].First:yyyy-MM-dd}"));
        Assert.Equal(Crowd("s183"), Crowd("s183"));
        Assert.NotEqual(Crowd("s183"), Crowd("s184"));
    }
}
