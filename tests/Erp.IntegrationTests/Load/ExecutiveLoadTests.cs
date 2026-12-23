using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// Performance of the executive workspace (slice S1.69c item 18; architecture reference section 12, standard page p95 under 2 seconds; R-571: dashboards are the usual slow spot) on the S1.52
/// load generator's synthetic customer: <c>ERP_EXEC_PERF_EMPLOYEES</c> employees (10,000 unless set; 50,000 for the second figure of <c>docs/performance/S1.69-executive.md</c>) with
/// <c>ERP_LOAD_HISTORY_MONTHS</c> months of attendance days (4 unless set) and a locked payroll month. The baseline executive and an HR administrator with the salary class ask for the dashboard
/// and the drill-downs the screen asks for, twenty times each; the 95th percentile of each is under two seconds. Run with the load suite (<c>Suite=Load</c>), never in the normal shards.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Load")]
public sealed class ExecutiveLoadTests(TenancyFixture fx)
{
    private const int Samples = 20;
    private const double TargetMs = 2_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Number(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : fallback;

    [Fact]
    public async Task S169c_FR_HRM_WSP_27_the_executive_dashboard_and_its_drill_downs_answer_at_p95_under_two_seconds()
    {
        var options = new LoadOptions(Number("ERP_EXEC_PERF_EMPLOYEES", 10_000), "s169c", Number("ERP_LOAD_HISTORY_MONTHS", 4));
        var a = await AccessHarness.ForTenantAsync(fx, "ex", ProductionHost.Settings(fx));
        a.Clock.Reset();
        var lines = new List<string> { $"employees {options.Employees}, history {options.HistoryMonths} months" };
        var w = await LoadGenerator.BuildAsync(a, fx, options, s => TestContext.Current.SendDiagnosticMessage("S1.69c " + s));
        var executive = await a.UserAsync(Ct, null, "executive");
        var c = w.Company;
        var pages = new (string Name, Guid User, string Url)[]
        {
            ("dashboard (executive)", executive, $"/api/hrm/executive/dashboard?companyId={c}"),
            ("dashboard (HR, with pay)", w.Hr, $"/api/hrm/executive/dashboard?companyId={c}"),
            ("headcount by department", executive, $"/api/hrm/executive/indicators/headcount?companyId={c}&level=department"),
            ("attendance today by location", executive, $"/api/hrm/executive/indicators/attendance_today?companyId={c}&level=location"),
            ("absenteeism by department", executive, $"/api/hrm/executive/indicators/absenteeism?companyId={c}&level=department"),
            ("absenteeism by region", executive, $"/api/hrm/executive/indicators/absenteeism?companyId={c}&level=region"),
            ("leave utilisation by department", executive, $"/api/hrm/executive/indicators/leave_utilisation?companyId={c}&level=department"),
            ("compensation by department (HR)", w.Hr, $"/api/hrm/executive/indicators/compensation?companyId={c}&level=department"),
            ("one department's absenteeism by location", executive, $"/api/hrm/executive/indicators/absenteeism?companyId={c}&level=location&unitId={w.SampleUnit}"),
            ("definitions", executive, "/api/hrm/executive/definitions"),
        };

        // Each tile alone, as the screen asks for it (R-1398), and the S1.30b live attendance dashboard over the same people for comparison (the attendance tile reuses its classification).
        var codes = (await a.GetAsync(w.Hr, "/api/hrm/executive/definitions", Ct)).Json.GetProperty("definitions").EnumerateArray().Select(d => d.GetProperty("code").GetString()!).ToList();
        pages = [.. pages, .. codes.Select(code => ($"tile {code} (HR)", w.Hr, $"/api/hrm/executive/dashboard?companyId={c}&codes={code}"))];
        var comparison = new[] { ("attendance dashboard S1.30b (comparison, no target here)", w.Hr, $"/api/hrm/attendance/dashboard?companyId={c}") };

        var misses = new List<string>();
        foreach (var (name, user, url) in pages)
        {
            var (timing, last) = await Timing.RepeatAsync(async () => await a.GetAsync(user, url, Ct), Samples);
            Assert.True(last.Status == HttpStatusCode.OK, name + ": " + last.Body);
            lines.Add($"{name}: median {timing.MedianMs:0} ms, p95 {timing.P95Ms:0} ms");
            if (timing.P95Ms >= TargetMs)
            {
                misses.Add($"{name} p95 {timing.P95Ms:0} ms");
            }
        }

        foreach (var (name, user, url) in comparison)
        {
            var (timing, last) = await Timing.RepeatAsync(async () => await a.GetAsync(user, url, Ct), Samples);
            Assert.True(last.Status == HttpStatusCode.OK, name + ": " + last.Body);
            lines.Add($"{name}: median {timing.MedianMs:0} ms, p95 {timing.P95Ms:0} ms");
        }

        // The screen: every tile asked for at once, as the browser does; the page is complete when the slowest answers.
        var (screen, _) = await Timing.RepeatAsync(async () =>
        {
            var answers = await Task.WhenAll(codes.Select(code => a.GetAsync(w.Hr, $"/api/hrm/executive/dashboard?companyId={c}&codes={code}", Ct)));
            Assert.All(answers, x => Assert.Equal(HttpStatusCode.OK, x.Status));
            return answers.Length;
        }, Samples);
        lines.Add($"screen, every tile in parallel (HR): median {screen.MedianMs:0} ms, p95 {screen.P95Ms:0} ms");
        if (screen.P95Ms >= TargetMs)
        {
            misses.Add($"screen p95 {screen.P95Ms:0} ms");
        }

        // The figures are there at this size: the headcount equals the employee master's total, and HR sees the pay tile.
        var hr = (await a.GetAsync(w.Hr, $"/api/hrm/executive/dashboard?companyId={c}", Ct)).Json;
        var headcount = hr.GetProperty("tiles").EnumerateArray().Single(t => t.GetProperty("code").GetString() == "headcount").GetProperty("people").GetInt64();
        var master = (await a.GetAsync(w.Hr, $"/api/hrm/hr-reports/employee_master?companyId={c}&limit=1", Ct)).Json.GetProperty("total").GetInt64();
        Assert.Equal(master, headcount);
        Assert.Contains(hr.GetProperty("tiles").EnumerateArray(), t => t.GetProperty("code").GetString() == "compensation" && t.GetProperty("available").GetBoolean());
        lines.Add($"headcount {headcount} = employee master {master}");

        var text = string.Join("\n", lines);
        TestContext.Current.SendDiagnosticMessage("S1.69c load:\n" + text);
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s169c-load-{options.Employees}.txt"), text, Ct);
        Assert.True(misses.Count == 0, "missed: " + string.Join("; ", misses) + "\n" + text);
    }
}
