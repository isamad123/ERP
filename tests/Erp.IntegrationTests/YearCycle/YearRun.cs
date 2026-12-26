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

    /// <summary>Runs the script to its end. <paramref name="check"/>: ask the invariants after every month; without it only the results are read at the end (the second run of invariant 9).</summary>
    public static async Task<YearRun> CompleteAsync(TenancyFixture fx, YearScript script, string prefix, bool check, Action<string>? log = null)
    {
        var watch = Stopwatch.StartNew();
        var run = new YearRun(fx, script);
        try
        {
            run.Company = await YearCompany.CreateAsync(await AccessHarness.ForTenantAsync(fx, prefix), fx, script);
            var simulation = new YearSimulation(run.Company, log);
            var engine = await run.Company.EngineAsync();
            run.Files = simulation.Files;
            run.Invariants = new YearInvariants(script, new YearBook(script), engine);
            await simulation.RunAsync(async month =>
            {
                if (check || month == script.Months[^1])
                {
                    run.Facts = await run.ReadAsync();
                }

                if (check)
                {
                    var checks = run.Invariants.After(month, run.Facts, run.Files);
                    run.Outcome.Add(checks, asBuilt: checks); // no reported defect is open: the product must give what the right book gives, and every difference is new (R-2128)
                    foreach (var line in run.Outcome.Checks.Where(c => c.Month == month).Select(c => $"   check {c.Id}: {c.Compared} compared, {c.Findings.Count} different; {string.Join("; ", c.Figures)}"))
                    {
                        log?.Invoke(line);
                    }
                }
            });
            if (check)
            {
                run.Outcome.AddAgain(run.Invariants.Again(run.Facts, run.Files));
                log?.Invoke($"   the closed months asked again: {run.Outcome.Again.Sum(c => c.Compared)} compared, {run.Outcome.Again.Sum(c => c.Findings.Count)} different");
            }

            run.Outcome.Hash = YearInvariants.Hash(YearInvariants.Figures(run.Facts, run.Files));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            run.Outcome.Stopped = e.Message;
            run.Failure = e;
        }

        run.Outcome.Took = watch.Elapsed;
        return run;
    }

    /// <summary>Why the simulation stopped, or null.</summary>
    public Exception? Failure { get; private set; }

    private async Task<YearFacts> ReadAsync()
    {
        await using var c = await LoadGenerator.AdministratorAsync(_fx, Company.Harness.Code);
        return await YearFacts.ReadAsync(c, Company);
    }

    public async ValueTask DisposeAsync()
    {
        if (Company is not null)
        {
            await Company.DisposeAsync();
        }
    }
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
            var twice = YearInvariants.SameTwice(Run.Outcome.Script.Months[^1], YearInvariants.Figures(Run.Facts, Run.Files), YearInvariants.Figures(Second.Facts, Second.Files));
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
