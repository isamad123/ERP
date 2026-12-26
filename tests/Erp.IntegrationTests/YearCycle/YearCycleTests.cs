using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// The year simulation suite (slice S1.83, CR-202 part 1; FR-KRN-QAS-01): fourteen months of a fictional company through the real API, worker and PostgreSQL, every invariant after every
/// month, the same seed twice, and the proof that each invariant can fail. Runs nightly and by hand (<c>.github/workflows/year-cycle.yml</c>), never in the required checks; the report
/// is written whatever the outcome. The normal suite keeps the simulator honest with two months (<see cref="YearCycleSmallTests"/>).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "YearCycle")]
public sealed class YearCycleTests(TenancyFixture fx, YearCycleFixture year) : IClassFixture<YearCycleFixture>
{
    public static TheoryData<string> Invariants => [.. YearInvariants.All.Select(a => a.Id)];

    public static TheoryData<string> Defects => [.. YearDefects.All.Select(d => d.Id)];

    public static TheoryData<string, string> Proofs
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var proof in YearProofs.OfTwoMonths.Concat(YearProofs.OfTheYear).Concat(YearProofs.OfPartTwo))
            {
                data.Add(proof.Invariant, proof.Name);
            }

            return data;
        }
    }

    private void ReachedTheEnd() => Assert.True(year.Run.Outcome.Stopped is null, year.Run.Outcome.Stopped + Environment.NewLine + (year.Run.Failure ?? year.Second.Failure));

    [Theory]
    [MemberData(nameof(Invariants))]
    public void FR_KRN_QAS_01_no_new_difference_in_fourteen_months(string invariant)
    {
        ReachedTheEnd();
        var checks = year.Run.Outcome.Checks.Where(c => c.Id == invariant).ToList();
        Assert.Equal(invariant == "9" ? 1 : 14, checks.Count);
        Assert.True(checks.Sum(c => c.Compared) > 0, "nothing was compared");
        var again = year.Run.Outcome.Again.Where(c => c.Id == invariant).ToList();
        Assert.Equal(YearInvariants.AskedAgain.Contains(invariant) ? 13 : 0, again.Count); // every closed month once more at the end (R-2241)
        Assert.All(again, c => Assert.True(c.Compared > 0, "nothing was compared again"));
        var fresh = year.Run.Outcome.New.Where(f => f.Invariant == invariant).ToList();
        Assert.True(fresh.Count == 0, $"{fresh.Count} new differences:{Environment.NewLine}{string.Join(Environment.NewLine, fresh.Take(60))}");
    }

    /// <summary>One case for each reported product defect: red until the product is corrected (R-2120), and red again if its figures are ever wrong again or no longer looked at.</summary>
    [Theory]
    [MemberData(nameof(Defects))]
    public void FR_KRN_QAS_01_reported_defect_is_corrected(string defect)
    {
        ReachedTheEnd();
        var reported = YearDefects.All.Single(d => d.Id == defect);
        Assert.True(year.Run.Outcome.LookedAt(reported), "none of its figures was looked at");
        var wrong = year.Run.Outcome.Wrong(reported);
        Assert.True(wrong.Count == 0, $"{reported.Title}: {wrong.Count} wrong figures:{Environment.NewLine}{string.Join(Environment.NewLine, wrong.Take(12))}");
    }

    /// <summary>S1.83g (FR-KRN-QAS-02): the product's own page, asked after every month of both companies, says what check 11 says: everything agrees.</summary>
    [Fact]
    public void FR_KRN_QAS_02_the_tie_out_page_of_the_product_agrees_after_every_month()
    {
        ReachedTheEnd();
        var pages = year.Run.Outcome.Pages;
        Assert.Equal(28, pages.Count);
        Assert.All(pages, p => Assert.True(p is { Status: "agrees", Lines: > 0 }, $"{p.Company}, {YearScript.Name(p.Month)}: {p.Status}, {p.Lines} lines{Environment.NewLine}{string.Join(Environment.NewLine, p.Wrong)}"));

        // The month of the move: the loan and the fund leave one company and arrive in the other (S1.83f), and no other month has such a line.
        foreach (var (company, codes) in new[] { ("first company", new[] { "loans_moved_out", "fund_moved_out" }), ("second company", ["loans_moved_in", "fund_moved_in"]) })
        {
            Assert.All(pages.Where(p => p.Company == company), p => Assert.All(codes, c => Assert.Equal(p.Month == YearScript.Day(2032, 3, 1), p.Codes.Contains(c))));
        }
    }

    [Theory]
    [MemberData(nameof(Proofs))]
    public async Task FR_KRN_QAS_01_a_figure_broken_on_purpose_is_named(string invariant, string broken)
    {
        ReachedTheEnd();
        var proof = YearProofs.Find(invariant, broken);
        if (!proof.InSecond)
        {
            await YearProofs.HoldsAsync(fx, year.Run.Company, year.Run.Invariants, year.Run.Files, year.Run.Facts, proof);
            return;
        }

        var there = year.Run.Second!;
        await YearProofs.HoldsAsync(fx, there.Company, there.Invariants, there.Files, there.Facts, proof with { Person = proof.Person[..^MonthCheck.Second.Length] });
    }

    [Fact]
    public async Task FR_KRN_QAS_01_a_result_that_differs_between_two_runs_is_named()
    {
        ReachedTheEnd();
        var broken = await YearProofs.BrokenAsync(fx, year.Run.Company, YearProofs.Find("1a", "a total raised by one"));
        var found = YearInvariants.SameTwice(YearScript.Day(2032, 8, 1), YearInvariants.Figures(year.Run.Facts, year.Run.Files), YearInvariants.Figures(broken, year.Run.Files)).Findings;
        Assert.Contains(found, f => f is { Invariant: "9", Person: "STEADY" } && f.Figure.Contains("2031-08-01", StringComparison.Ordinal) && f.Figure.Contains("payslip", StringComparison.Ordinal));
        Assert.NotEqual(year.Run.Outcome.Hash, YearInvariants.Hash(YearInvariants.Figures(broken, year.Run.Files)));
    }

    [Fact]
    public async Task FR_KRN_QAS_01_the_report_is_written_for_every_month_and_check()
    {
        var html = await File.ReadAllTextAsync(Path.Combine(YearCycleFixture.ReportFolder, "year-cycle-report.html"), TestContext.Current.CancellationToken);
        Assert.StartsWith("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.Contains("Not covered", html, StringComparison.Ordinal);
        ReachedTheEnd();
        Assert.All(year.Run.Outcome.Script.Months, m => Assert.Contains($"<h3>{YearScript.Name(m)}</h3>", html, StringComparison.Ordinal));
        Assert.All(year.Run.Outcome.Script.People, p => Assert.Contains(p.Key, html, StringComparison.Ordinal));
    }
}
