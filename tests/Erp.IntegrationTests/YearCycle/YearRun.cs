using System.Diagnostics;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Load;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>One whole simulation on a customer of its own, with the invariants asked after every month.</summary>
internal sealed class YearRun : IAsyncDisposable
{
    private readonly TenancyFixture _fx;

    private YearRun(TenancyFixture fx, YearScript script)
    {
        _fx = fx;
        Outcome = new YearOutcome { Script = script };
    }

    public YearOutcome Outcome { get; }

    public YearCompany Company { get; private set; } = null!;

    public YearInvariants Invariants { get; private set; } = null!;

    public YearFiles Files { get; private set; } = null!;

    /// <summary>The stored rows at the end of the last month.</summary>
    public YearFacts Facts { get; private set; } = null!;

    /// <summary>The second company of the group (R-2371); null when the script moves nobody there.</summary>
    public YearSecond? Second { get; private set; }

    /// <summary>Every figure of both companies as lines of text (check 9).</summary>
    public IReadOnlyList<string> Figures() =>
    [
        .. YearInvariants.Figures(Facts, Files),
        .. Second is { } s ? YearInvariants.Figures(s.Facts, s.Files).Select(l => l.Split('|', 3)).Select(p => $"{p[0]}|{p[1]}{MonthCheck.Second}|{p[2]}") : [],
    ];

    /// <summary>The first company's checks with the second one's taken in.</summary>
    private static IReadOnlyList<MonthCheck> Both(IReadOnlyList<MonthCheck> first, IReadOnlyList<MonthCheck>? second)
    {
        foreach (var check in second ?? [])
        {
            first.Single(c => c.Id == check.Id && c.Month == check.Month).TakeIn(check);
        }

        return first;
    }

    /// <summary>Runs the script to its end. <paramref name="check"/>: ask the invariants after every month; without it only the results are read at the end (the second run of invariant 9).</summary>
    public static async Task<YearRun> CompleteAsync(TenancyFixture fx, YearScript script, string prefix, bool check, Action<string>? log = null)
    {
        var watch = Stopwatch.StartNew();
        var run = new YearRun(fx, script);
        try
        {
            run.Company = await YearCompany.CreateAsync(await AccessHarness.ForTenantAsync(fx, prefix), fx, script);
            YearSimulation? there = null;
            YearInvariants? thereAsBuilt = null;
            var book = new YearBook(script);
            if (script.People.Any(p => p.Leaves is { ToSecondCompany: true }))
            {
                var scriptThere = YearScript.Second(script, book);
                run.Outcome.Second = scriptThere;
                var company = await YearCompany.CreateAsync(run.Company.Harness, fx, scriptThere, run.Company);
                there = new YearSimulation(company, log is null ? null : line => log("[second company] " + line));
                var its = await company.EngineAsync();
                run.Second = new YearSecond(company, new YearInvariants(scriptThere, new YearBook(scriptThere), its), there.Files);
                thereAsBuilt = new YearInvariants(scriptThere, new YearBook(YearScript.Second(script, new YearBook(script, asBuilt: true)), asBuilt: true), its);
            }

            var simulation = new YearSimulation(run.Company, log, there);
            var engine = await run.Company.EngineAsync();
            run.Files = simulation.Files;
            run.Invariants = new YearInvariants(script, book, engine);
            var asBuilt = new YearInvariants(script, new YearBook(script, asBuilt: true), engine);
            await simulation.RunAsync(async month =>
            {
                if (check || month == script.Months[^1])
                {
                    run.Facts = await run.ReadAsync(run.Company);
                    if (run.Second is { } s)
                    {
                        s.Facts = await run.ReadAsync(s.Company);
                    }
                }

                if (check)
                {
                    foreach (var company in new[] { run.Company, run.Second?.Company }.OfType<YearCompany>())
                    {
                        await run.AskPageAsync(company, month, log);
                    }

                    run.Outcome.Add(Both(run.Invariants.After(month, run.Facts, run.Files), run.Second?.Invariants.After(month, run.Second.Facts, run.Second.Files)),
                        Both(asBuilt.After(month, run.Facts, run.Files), run.Second is { } s ? thereAsBuilt!.After(month, s.Facts, s.Files) : null));
                    foreach (var line in run.Outcome.Checks.Where(c => c.Month == month).Select(c => $"   check {c.Id}: {c.Compared} compared, {c.Findings.Count} different; {string.Join("; ", c.Figures)}"))
                    {
                        log?.Invoke(line);
                    }
                }
            });
            if (check)
            {
                run.Outcome.AddAgain(Both(run.Invariants.Again(run.Facts, run.Files), run.Second?.Invariants.Again(run.Second.Facts, run.Second.Files)));
                log?.Invoke($"   the closed months asked again: {run.Outcome.Again.Sum(c => c.Compared)} compared, {run.Outcome.Again.Sum(c => c.Findings.Count)} different");
            }

            run.Outcome.Hash = YearInvariants.Hash(run.Figures());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            run.Outcome.Stopped = e.Message;
            run.Failure = e;
        }

        run.Outcome.Took = watch.Elapsed;
        return run;
    }

    /// <summary>What the product's own tie-out page says of the month (S1.83g, FR-KRN-QAS-02), kept with every line that is not "agrees".</summary>
    private async Task AskPageAsync(YearCompany company, DateOnly month, Action<string>? log)
    {
        var name = ReferenceEquals(company, Company) ? "first company" : "second company";
        var answer = await company.Harness.GetAsync(company.Hr, $"/api/hrm/payroll-tie-out?companyId={company.Company}&month={month:yyyy-MM}", TestContext.Current.CancellationToken);
        if (answer.Status != System.Net.HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"the tie-out page of {YearScript.Name(month)} answered {answer.Status}: {answer.Body}");
        }

        var lines = answer.Json.GetProperty("lines").EnumerateArray().ToList();
        var wrong = lines.Where(l => l.GetProperty("status").GetString() != "agrees").Select(l => l.ToString()).ToList();
        Outcome.Pages.Add(new TieOutPageAnswer(name, month, answer.Json.GetProperty("status").GetString() ?? "hidden", lines.Count, wrong, [.. lines.Select(l => l.GetProperty("code").GetString()!)]));
        log?.Invoke($"   the product's tie-out page, {name}: {answer.Json.GetProperty("status").GetString()}, {lines.Count} lines{string.Concat(wrong.Select(w => Environment.NewLine + "      " + w))}");
    }

    /// <summary>Why the simulation stopped, or null.</summary>
    public Exception? Failure { get; private set; }

    private async Task<YearFacts> ReadAsync(YearCompany company)
    {
        await using var c = await LoadGenerator.AdministratorAsync(_fx, company.Harness.Code);
        return await YearFacts.ReadAsync(c, company);
    }

    public async ValueTask DisposeAsync()
    {
        if (Second is { } s)
        {
            await s.Company.DisposeAsync();
        }

        if (Company is not null)
        {
            await Company.DisposeAsync();
        }
    }
}

/// <summary>The second company of a run: its set-up, its checks, its files and the rows read last.</summary>
internal sealed class YearSecond(YearCompany company, YearInvariants invariants, YearFiles files)
{
    public YearCompany Company { get; } = company;

    public YearInvariants Invariants { get; } = invariants;

    public YearFiles Files { get; } = files;

    public YearFacts Facts { get; set; } = YearFacts.Nothing;
}

/// <summary>The fourteen months, run twice side by side on two customers, and the report; made once for all tests of <see cref="YearCycleTests"/>.</summary>
public sealed class YearCycleFixture(TenancyFixture fx) : IAsyncLifetime
{
    internal YearRun Run { get; private set; } = null!;

    internal YearRun Second { get; private set; } = null!;

    /// <summary>Where the report goes: <c>ERP_YEAR_REPORT</c>, else a folder of the test output.</summary>
    public static string ReportFolder => Environment.GetEnvironmentVariable("ERP_YEAR_REPORT") is { Length: > 0 } folder ? folder : Path.Combine(AppContext.BaseDirectory, "year-cycle");

    public static string Seed => Environment.GetEnvironmentVariable("ERP_YEAR_SEED") is { Length: > 0 } seed ? seed : "s183";

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(ReportFolder);
        var diary = Path.Combine(ReportFolder, "year-cycle-diary.log");
        await File.WriteAllTextAsync(diary, string.Empty, ct);
        var both = await Task.WhenAll(
            YearRun.CompleteAsync(fx, YearScript.Full(Seed), "yca", check: true, line => File.AppendAllText(diary, line + Environment.NewLine)),
            YearRun.CompleteAsync(fx, YearScript.Full(Seed), "ycb", check: false));
        (Run, Second) = (both[0], both[1]);
        if (Run.Failure is null && Second.Failure is null)
        {
            var twice = YearInvariants.SameTwice(Run.Outcome.Script.Months[^1], Run.Figures(), Second.Figures());
            Run.Outcome.Checks.Add(twice);
            Run.Outcome.New.AddRange(twice.Findings);
            Run.Outcome.SecondHash = Second.Outcome.Hash;
        }
        else
        {
            Run.Outcome.Stopped ??= "the second run stopped: " + Second.Outcome.Stopped;
        }

        await YearReport.WriteAsync(Run.Outcome, ReportFolder, ct);
        TestContext.Current.SendDiagnosticMessage("year simulation report: " + ReportFolder);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var run in new[] { Run, Second })
        {
            if (run is not null)
            {
                await run.DisposeAsync();
            }
        }
    }
}
