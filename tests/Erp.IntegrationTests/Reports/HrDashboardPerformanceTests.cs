#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Reports;

/// <summary>
/// Query performance of the HR dashboard and the standard HR reports (slice S1.51b Build item 5, CR-113; FR-HRM-RPT-01, RPT-02; architecture reference section 12, standard page p95 under 2 seconds):
/// a customer of its own with many employees (50,000 by default, the size of CR-113; <c>ERP_RPT_PERF_EMPLOYEES=10000</c> gives the 10,000 figures of docs/performance/S1.51b-hr-dashboard.md), spread over twenty units, three years of
/// joining dates, leavers, contract ends, open probations and one hire or exit event each, written as copies of rows the real services made; then the dashboard and every report page asked for as an
/// administrator the way the screen asks (page, totals and count), twenty times each; the 95th percentile of each is under two seconds. A page's names are looked up once per page, never per row (R-251).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
public sealed class HrDashboardPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Samples = 20;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Employees => int.TryParse(Environment.GetEnvironmentVariable("ERP_RPT_PERF_EMPLOYEES"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 50_000;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task S151b_FR_HRM_RPT_01_the_dashboard_and_every_hr_report_answer_at_p95_under_two_seconds_for_the_load_dataset()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (seed, _) = await o.HireAsync();
        var places = new List<(Guid OrgUnit, Guid Branch)> { o.Place };
        for (var i = 1; i < 20; i++)
        {
            places.Add(await _h.PlaceAsync(o.Company, Ct));
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        var stopwatch = Stopwatch.StartNew();
        await CloneAsync(o, seed, places, tag);
        var timings = new List<string> { $"employees {Employees}", $"load {stopwatch.Elapsed.TotalSeconds:0.0}s" };

        var today = o.Today;
        var from = ReportOrg.Iso(today.AddDays(-365));
        var to = ReportOrg.Iso(today);
        var pages = new (string Name, string Url)[]
        {
            ("dashboard", $"/api/hrm/hr-dashboard?companyId={o.Company}"),
            ("dashboard (one unit)", $"/api/hrm/hr-dashboard?companyId={o.Company}&unitId={places[3].OrgUnit}"),
            ("employee_master", $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=100"),
            ("employee_master (search)", $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=100&search=LE{tag}77"),
            ("employee_master (age)", $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=100&ageFrom=30&ageTo=39"),
            ("strength by unit", $"/api/hrm/hr-reports/strength?companyId={o.Company}&groupBy=unit"),
            ("strength by grade", $"/api/hrm/hr-reports/strength?companyId={o.Company}&groupBy=grade"),
            ("movements", $"/api/hrm/hr-reports/movements?companyId={o.Company}&from={from}&to={to}&limit=100"),
            ("celebrations", $"/api/hrm/hr-reports/celebrations?companyId={o.Company}&days=30&limit=100"),
            ("document_expiry", $"/api/hrm/hr-reports/document_expiry?companyId={o.Company}&days=60&limit=100"),
            ("expiries", $"/api/hrm/hr-reports/expiries?companyId={o.Company}&days=60&limit=100"),
        };

        foreach (var (name, url) in pages)
        {
            var warm = await _h.GetAsync(o.Hr, url, Ct); // the first call of a query shape compiles it
            Assert.True(warm.Status == HttpStatusCode.OK, name + ": " + warm.Body);
            var times = new List<long>();
            for (var i = 0; i < Samples; i++)
            {
                var watch = Stopwatch.StartNew();
                var answer = await _h.GetAsync(o.Hr, url, Ct);
                watch.Stop();
                Assert.Equal(HttpStatusCode.OK, answer.Status);
                times.Add(watch.ElapsedMilliseconds);
            }

            times.Sort();
            var p95 = times[(int)Math.Ceiling(Samples * 0.95) - 1];
            timings.Add($"{name}: median {times[Samples / 2]} ms, p95 {p95} ms");
            Assert.True(p95 < 2000, $"{name} took {p95} ms at p95 for {Employees} employees; {string.Join("; ", timings)}");
        }

        // The tile still equals its list at this size.
        var tiles = (await _h.GetAsync(o.Hr, $"/api/hrm/hr-dashboard?companyId={o.Company}", Ct)).Json.GetProperty("tiles").GetProperty("headcount").GetProperty("total").GetInt64();
        var master = (await _h.GetAsync(o.Hr, $"/api/hrm/hr-reports/employee_master?companyId={o.Company}&limit=1", Ct)).Json.GetProperty("total").GetInt64();
        Assert.Equal(master, tiles);
        timings.Add($"headcount tile {tiles} = master {master}");
        TestContext.Current.SendDiagnosticMessage("S1.51b load: " + string.Join("; ", timings));
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "s151b-load.txt"), string.Join("\n", timings), Ct);
    }

    /// <summary>
    /// Copies of real rows with new keys: persons with a gender and a date of birth that vary, employments with joining dates over three years (eight in a hundred left, five in a hundred end a
    /// contract soon), assignments spread over twenty units, one hire or separation event each and a probation for five in a hundred.
    /// </summary>
    private async Task CloneAsync(ReportOrg o, Guid seed, List<(Guid OrgUnit, Guid Branch)> places, string tag)
    {
        var units = "array[" + string.Join(",", places.Select(p => $"'{p.OrgUnit}'")) + "]::uuid[]";
        var branches = "array[" + string.Join(",", places.Select(p => $"'{p.Branch}'")) + "]::uuid[]";
        var today = ReportOrg.Iso(o.Today);
        var statements = new[]
        {
            $"""
            insert into hrm.persons
            select r.*
            from hrm.persons t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object('id', md5('{tag}p' || g)::uuid, 'person_no', 'LP{tag}' || g,
                    'gender', case when g % 3 = 0 then 'female' else 'male' end,
                    'date_of_birth', date '{today}' - (20 * 365 + ((g::bigint * 7919) % (40 * 365))::int))) r
            where t.id = (select person_id from hrm.employments where id = '{seed}')
            """,
            $"""
            insert into hrm.employments
            select r.*
            from hrm.employments t, generate_series(1, {Employees}) g,
                 lateral (select date '{today}' - (30 + ((g::bigint * 104729) % 1000)::int) as joined) j,
                 lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}e' || g)::uuid, 'person_id', md5('{tag}p' || g)::uuid,
                    'employee_no', 'LE{tag}' || g, 'user_ref', null, 'previous_employment_id', null, 'joining_date', j.joined, 'service_start_date', j.joined,
                    'status', case when g % 100 < 8 then 'separated' else 'active' end,
                    'separation_date', case when g % 100 < 8 then (j.joined + 20 + (g % 60))::date else null end,
                    'expected_end_date', case when g % 100 between 50 and 54 then (date '{today}' + (g % 55))::date else null end)) r
            where t.id = '{seed}'
            """,
            $"""
            insert into hrm.employment_assignments
            select r.*
            from hrm.employment_assignments t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                    'org_unit_id', ({units})[1 + g % 20], 'branch_id', ({branches})[1 + g % 20],
                    'valid_from', (select joining_date from hrm.employments where id = md5('{tag}e' || g)::uuid))) r
            where t.id = (select id from hrm.employment_assignments where employment_id = '{seed}' order by valid_from limit 1)
            """,
            $"""
            insert into hrm.employment_events
            select r.*
            from hrm.employment_events t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employment_events, to_jsonb(t) || jsonb_build_object('id', md5('{tag}v' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                    'effective_date', (select joining_date from hrm.employments where id = md5('{tag}e' || g)::uuid))) r
            where t.id = (select id from hrm.employment_events where employment_id = '{seed}' and kind = 'hire' order by effective_date limit 1)
            """,
            $"""
            insert into hrm.employment_events
            select r.*
            from hrm.employment_events t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employment_events, to_jsonb(t) || jsonb_build_object('id', md5('{tag}x' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                    'kind', 'separation', 'reason_code', 'resignation',
                    'effective_date', (select separation_date from hrm.employments where id = md5('{tag}e' || g)::uuid))) r
            where g % 100 < 8 and t.id = (select id from hrm.employment_events where employment_id = '{seed}' and kind = 'hire' order by effective_date limit 1)
            """,
            $"""
            insert into hrm.probation_records (id, company_id, employment_id, start_date, end_date, status, created_at, created_by, updated_at, updated_by, row_version)
            select md5('{tag}b' || g)::uuid, '{o.Company}', md5('{tag}e' || g)::uuid, date '{today}' - 60, date '{today}' + (g % 70), 'in_progress', now(), '{o.Hr}', now(), '{o.Hr}', 1
            from generate_series(1, {Employees}) g where g % 100 between 20 and 24
            """,
            "analyze hrm.persons, hrm.employments, hrm.employment_assignments, hrm.employment_events, hrm.probation_records",
        };
        await using var connection = await _h.OwnerAsync(null, Ct);
        foreach (var sql in statements)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 900 };
            var watch = Stopwatch.StartNew();
            await command.ExecuteNonQueryAsync(Ct);
            TestContext.Current.SendDiagnosticMessage($"S1.51b load step {watch.Elapsed.TotalSeconds:0.0}s: {sql.Trim()[..50].ReplaceLineEndings(" ")}");
        }

        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.employments where company_id = $1", Ct, o.Company) >= Employees);
    }
}
