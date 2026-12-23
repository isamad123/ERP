using System.Diagnostics;
using System.Globalization;
using System.Text;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>Timings of repeated calls: median, 95th percentile (nearest rank) and the largest.</summary>
internal sealed record Timing(int Count, double MedianMs, double P95Ms, double MaxMs)
{
    public static Timing Of(IReadOnlyCollection<double> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        Assert.NotEmpty(samples);
        var sorted = samples.Order().ToArray();
        return new Timing(sorted.Length, Rank(sorted, 0.5), Rank(sorted, 0.95), sorted[^1]);
    }

    private static double Rank(double[] sorted, double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];

    public static async Task<(Timing Timing, T Last)> RepeatAsync<T>(Func<Task<T>> call, int samples, int warmups = 1)
    {
        ArgumentNullException.ThrowIfNull(call);
        for (var i = 0; i < warmups; i++)
        {
            await call(); // the first call of a query shape compiles it
        }

        var times = new List<double>(samples);
        T last = default!;
        for (var i = 0; i < samples; i++)
        {
            var w = Stopwatch.StartNew();
            last = await call();
            times.Add(w.Elapsed.TotalMilliseconds);
        }

        return (Of(times), last);
    }
}

/// <summary>
/// Host settings of the load test's API hosts: the caches and pools production has, which the other tests' hosts switch off so that a change made with SQL is seen at once. The settings are read again
/// after a second (S1.09a), a customer is looked up in the control plane every 30 seconds, not on every request, and control-plane connections are pooled. Until S1.76c only the first was
/// set: every request of the 1.0 runs opened control-plane connections of its own, so their figures are on the slow side (R-1811).
/// </summary>
internal static class ProductionHost
{
    public static Dictionary<string, string?> Settings(TenancyFixture fx)
    {
        ArgumentNullException.ThrowIfNull(fx);
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Settings:RefreshMilliseconds"] = "1000",
            ["Tenancy:HostCacheSeconds"] = "30",
            ["ConnectionStrings:ControlPlane"] = new Npgsql.NpgsqlConnectionStringBuilder(fx.Options.ConnectionString) { Pooling = true }.ConnectionString,
        };
    }
}

/// <summary>
/// The results of one load run against the targets (slice S1.52 Build item 5): every measure with its target and whether it was met, written as a Markdown
/// section for <c>docs/performance/release-1.0-load-report.md</c> to the file named in <c>ERP_LOAD_REPORT</c> (and to the temporary folder). The Release 1.1 scenarios
/// (S1.76c) name their release, which goes before the file's extension, so one run of the suite keeps both reports.
/// </summary>
internal sealed class LoadReport(LoadOptions options, string release = "")
{
    private readonly List<(string Area, string Measure, string Value, string Target, bool? Met)> _rows = [];
    private readonly List<string> _notes = [];

    public IReadOnlyList<string> Misses => _rows.Where(r => r.Met == false).Select(r => $"{r.Area}: {r.Measure} = {r.Value} (target {r.Target})").ToList();

    public void Add(string area, string measure, string value, string target = "", bool? met = null) => _rows.Add((area, measure, value, target, met));

    public void Note(string text) => _notes.Add(text);

    public static string Seconds(TimeSpan t) => t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";

    public static string Ms(double ms) => ms.ToString("0", CultureInfo.InvariantCulture) + " ms";

    public string Markdown(string environment)
    {
        var b = new StringBuilder();
        b.AppendLine(CultureInfo.InvariantCulture, $"### Run of {options.Employees:N0} employees, seed `{options.Seed}`, {options.HistoryMonths} months at rest");
        b.AppendLine();
        b.AppendLine(environment);
        b.AppendLine();
        b.AppendLine("| Area | Measure | Result | Target | Met |");
        b.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var r in _rows)
        {
            b.AppendLine(CultureInfo.InvariantCulture, $"| {r.Area} | {r.Measure} | {r.Value} | {r.Target} | {(r.Met is null ? string.Empty : r.Met.Value ? "yes" : "**no**")} |");
        }

        if (_notes.Count > 0)
        {
            b.AppendLine();
            foreach (var n in _notes)
            {
                b.AppendLine("- " + n);
            }
        }

        return b.ToString();
    }

    public async Task WriteAsync(string environment, CancellationToken ct)
    {
        var text = Markdown(environment);
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"{(release.Length == 0 ? "s152" : "s176c-" + release)}-load-{options.Employees}.md"), text, ct);
        if (Environment.GetEnvironmentVariable("ERP_LOAD_REPORT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(release.Length == 0 ? file : Path.ChangeExtension(file, release + Path.GetExtension(file)), text, ct);
        }

        TestContext.Current.SendDiagnosticMessage(text);
    }

    /// <summary>The machine, the server's settings and the build a run was measured with (ruling Q1: a figure is quoted only with its machine).</summary>
    public static async Task<string> EnvironmentAsync(AccessHarness a, CancellationToken ct)
    {
        var cpu = File.Exists("/proc/cpuinfo") ? (await File.ReadAllLinesAsync("/proc/cpuinfo", ct)).FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() : null;
        await using var c = await LoadGenerator.AdministratorAsync(a.Fixture, a.Code);
        await using var command = new Npgsql.NpgsqlCommand("""
            select version(), string_agg(name || '=' || setting || coalesce(unit, ''), ', ' order by name) from pg_settings
            where name in ('shared_buffers', 'work_mem', 'effective_cache_size', 'maintenance_work_mem', 'max_connections', 'max_wal_size', 'synchronous_commit', 'random_page_cost', 'jit')
            """, c);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
#if DEBUG
        const string build = "Debug";
#else
        const string build = "Release";
#endif
        return $"Environment: {Environment.ProcessorCount} logical processors ({cpu ?? "unknown"}), {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0:0.0} GiB memory, {Environment.OSVersion}, .NET {Environment.Version} ({build} build); "
            + $"API hosts, worker and PostgreSQL on the same machine; {reader.GetString(0).Split(" on ")[0]}; settings {reader.GetString(1)}. Measured {DateTime.UtcNow:yyyy-MM-dd} (UTC).";
    }
}
