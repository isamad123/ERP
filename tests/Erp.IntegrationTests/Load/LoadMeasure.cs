using System.Diagnostics;
using System.Globalization;
using System.Text;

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
/// The results of one load run against the targets (slice S1.52 Build item 5): every measure with its target and whether it was met, written as a Markdown
/// section for <c>docs/performance/release-1.0-load-report.md</c> to the file named in <c>ERP_LOAD_REPORT</c> (and to the temporary folder).
/// </summary>
internal sealed class LoadReport(LoadOptions options)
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
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s152-load-{options.Employees}.md"), text, ct);
        if (Environment.GetEnvironmentVariable("ERP_LOAD_REPORT") is { Length: > 0 } file)
        {
            await File.WriteAllTextAsync(file, text, ct);
        }

        TestContext.Current.SendDiagnosticMessage(text);
    }
}
