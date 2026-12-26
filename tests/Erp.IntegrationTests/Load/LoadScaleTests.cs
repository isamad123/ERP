#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// The release 1.0 load and scale test (slice S1.52; GHR-01, NFR-01, NFR-02, NFR-09, FR-HRM-PAY-34, invariant 10). Two customers on one PostgreSQL server (ruling
/// Q2): A is the synthetic customer of <see cref="LoadOptions"/> (<c>ERP_LOAD_EMPLOYEES</c>, 2,000 unless set; the manual workflow <c>load-test.yml</c> runs 10,000 and
/// 50,000) and B a small neighbour. In order, on A: 10,000 punches pushed by twenty devices at a shift start (NFR-02: within 15 minutes), the attendance month of the
/// 500 employees of the sample unit on three shifts (GHR-01: under 5 minutes), the nightly run over everyone, 1,000 approval requests and the approver's inbox, every
/// catalogued report and dashboard and the main lists (standard page p95 under 2 seconds), then the payroll of everyone through every stage (GHR-01: 10,000 in under
/// 15 minutes). While A's payroll calculates, B's people keep working and asking for A's records: B's p95 stays within 1.5 times its idle p95 (ruling Q3) and no
/// answer crosses customers. Every figure goes to the report (<c>ERP_LOAD_REPORT</c>); the test fails on a missed target after writing it. Only the manual workflow
/// runs it (<c>Suite=Load</c>); the normal suite keeps the generator honest (<see cref="LoadGeneratorTests"/>) and the smaller performance tests.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Load")]
public sealed class LoadScaleTests(TenancyFixture fx)
{
    private static readonly TimeSpan PayrollTarget = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan AttendanceTarget = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PeakTarget = TimeSpan.FromMinutes(15);
    private const double PageTargetMs = 2_000;
    private const double NeighbourFactor = 1.5;

    /// <summary>The hosts run with the production refresh interval of settings (1 second; the other tests' hosts check on every read, S1.09a).</summary>
    private static readonly Dictionary<string, string?> ProductionHost = new(StringComparer.Ordinal) { ["Settings:RefreshMilliseconds"] = "1000" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Log(string text) => TestContext.Current.SendDiagnosticMessage("S1.52 " + text);

    [Fact]
    public async Task S152_GHR_01_NFR_01_NFR_02_NFR_09_FR_HRM_PAY_34_a_synthetic_customer_meets_the_release_targets_without_slowing_its_neighbour()
    {
        var o = LoadOptions.FromEnvironment();
        var report = new LoadReport(o);
        var a = await AccessHarness.ForTenantAsync(fx, "la", ProductionHost);
        var b = await AccessHarness.ForTenantAsync(fx, "lb", ProductionHost);
        a.Clock.Reset();
        b.Clock.Reset();

        var generation = Stopwatch.StartNew();
        var w = await LoadGenerator.BuildAsync(a, fx, o, Log);
        generation.Stop();
        report.Add("Data", "Generation (API templates and SQL copies)", LoadReport.Seconds(generation.Elapsed));
        foreach (var (step, time) in w.Steps.Where(s => s.Time > TimeSpan.FromSeconds(5)))
        {
            report.Add("Data", "of which " + step, LoadReport.Seconds(time));
        }

        report.Add("Data", "Data hash (same seed, same day: same hash)", "`" + w.DataHash + "`");
        var neighbour = await LoadGenerator.BuildAsync(b, fx, new LoadOptions(200, "nb152", 2));
        await SizesAsync(a, report);

        var probe = new Neighbour(a, b, w, neighbour);
        await PeakAsync(a, w, report);
        await AttendanceAsync(a, w, report);
        await InboxAsync(a, w, report);
        await PagesAsync(a, w, report, null);
        var run = await PayrollAsync(a, w, report, probe);
        await PagesAsync(a, w, report, run);
        await SizesAsync(a, report, "after the scenarios");

        await report.WriteAsync(await EnvironmentAsync(a), Ct);
        Assert.True(report.Misses.Count == 0, "missed targets:\n" + string.Join("\n", report.Misses));
    }

    // ------------------------------------------------------------------ the punch peak (NFR-02)

    /// <summary>
    /// 10,000 "in" punches at a shift start, pushed by twenty devices at once in batches of 50 (the gateway's way), each signed with the device's secret, through the
    /// real push endpoint and the one punch store (S1.27b). Target: all stored within 15 minutes.
    /// </summary>
    private static async Task PeakAsync(AccessHarness a, LoadWorld w, LoadReport report)
    {
        var punches = w.Options.Mapped;
        var now = a.Clock.UtcNow;
        var perDevice = Enumerable.Range(1, punches).GroupBy(g => g % LoadOptions.Devices).ToDictionary(x => x.Key, x => x.ToList());
        var pushTimes = new ConcurrentBag<double>();
        var failures = new ConcurrentBag<string>();
        var watch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(perDevice, new ParallelOptions { MaxDegreeOfParallelism = LoadOptions.Devices, CancellationToken = Ct }, async (device, ct) =>
        {
            using var client = TenancyFixture.Client(a.App, TenancyFixture.HostOf(a.Code), a.Token(w.Pusher));
            foreach (var batch in device.Value.Chunk(50))
            {
                var body = JsonSerializer.Serialize(new
                {
                    records = batch.Select(g => new { userNo = "L" + g.ToString(CultureInfo.InvariantCulture), at = now.AddSeconds(-(g % 900)).ToString("O", CultureInfo.InvariantCulture), direction = "in" }),
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/hrm/attendance/devices/{w.Devices[device.Key]}/push") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                request.Headers.Add("X-Erp-Signature", DeviceRules.SignatureHeader(w.DeviceSecret, a.Clock.UtcNow.ToUnixTimeSeconds(), body));
                var t = Stopwatch.StartNew();
                using var response = await client.SendAsync(request, ct);
                pushTimes.Add(t.Elapsed.TotalMilliseconds);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    failures.Add($"{response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
                }
            }
        });
        watch.Stop();
        Assert.True(failures.IsEmpty, string.Join("\n", failures.Take(3)));
        var stored = await a.ScalarAsync<long>("select count(*) from hrm.attendance_events where source = 'biometric' and received_at >= $1", Ct, now);
        Assert.Equal((long)punches, stored);
        var pushes = Timing.Of([.. pushTimes]);
        report.Add("Punch peak (NFR-02)", $"{punches:N0} punches by {LoadOptions.Devices} devices, batches of 50, all stored", LoadReport.Seconds(watch.Elapsed), "under 15 min (10,000)",
            watch.Elapsed < PeakTarget * Math.Max(1.0, punches / 10_000.0));
        report.Add("Punch peak (NFR-02)", "one push of 50: median / p95", $"{LoadReport.Ms(pushes.MedianMs)} / {LoadReport.Ms(pushes.P95Ms)}");
    }

    // ------------------------------------------------------------------ attendance processing (GHR-01)

    /// <summary>
    /// The attendance engine (S1.29) through its job: the payroll month of the sample unit's 500 employees on three shifts (one crossing midnight), then the nightly
    /// run (the last two days of every employment).
    /// </summary>
    private static async Task AttendanceAsync(AccessHarness a, LoadWorld w, LoadReport report)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx: a.Fixture, a.Code, a.Clock, Ct);
        var p = w.Pay.Period;
        var month = await TimedJobAsync(jobs, "hrm.attendance_process", new { from = LoadGenerator.Iso(p.Start), to = LoadGenerator.Iso(p.End), org_unit_id = w.SampleUnit }, w);
        var sampleDays = await a.ScalarAsync<long>("""
            select count(*) from hrm.attendance_days d join hrm.employment_assignments x on x.employment_id = d.employment_id and x.org_unit_id = $1
            where d.work_date between $2 and $3 and d.superseded_at is null
            """, Ct, w.SampleUnit, p.Start, p.End);
        Assert.Equal((long)w.Options.Sample * (p.End.DayNumber - p.Start.DayNumber + 1), sampleDays);
        var target = AttendanceTarget * Math.Max(1.0, w.Options.Sample / 500.0);
        report.Add("Attendance (GHR-01)", $"Month of {w.Options.Sample:N0} employees on three shifts ({sampleDays:N0} days) worked out", LoadReport.Seconds(month), $"under {target.TotalMinutes:0.#} min (5 min per 500)", month < target);

        var nightly = await TimedJobAsync(jobs, "hrm.attendance_process", new { }, w);
        var nightlyDays = await a.ScalarAsync<long>("select count(*) from hrm.attendance_days where work_date between $1 and $2 and superseded_at is null", Ct, w.Today.AddDays(-2), w.Today.AddDays(-1));
        // The expected days come from the roster lines and shifts of the last two days and the harness clock (R-586), never from the weekday the test runs on.
        var shapes = await a.ScalarAsync<string?>("""
            select string_agg(q.work_date::text || '|' || coalesce(q.start_time::text, '') || '|' || coalesce(q.end_time::text, '') || '|' || q.crosses || '|' || q.n, ';' order by q.work_date, q.start_time)
            from (select l.work_date, sh.start_time, sh.end_time, coalesce(sh.crosses_midnight, false) as crosses, count(*) as n
                  from hrm.roster_lines l left join hrm.shifts sh on sh.id = l.shift_id
                  where l.work_date between $1 and $2 group by 1, 2, 3, 4) q
            """, Ct, w.Today.AddDays(-2), w.Today.AddDays(-1));
        var window = (int)ReportOrg.PolicyParameters.GetType().GetProperty("shiftWindowMinutes")!.GetValue(ReportOrg.PolicyParameters)!;
        var nowLocal = TimeZoneInfo.ConvertTime(a.Clock.UtcNow, LoadGenerator.Karachi).DateTime;
        var expected = NightlyExpectation.Expected(NightlyExpectation.Parse(shapes), window, nowLocal);
        Assert.True(expected >= w.Options.Clones, $"the expectation is empty: {shapes}");
        Assert.Equal(expected, nightlyDays);
        report.Add("Attendance (GHR-01)", $"Nightly run: last two days of {w.Options.Employees:N0} employments ({nightlyDays:N0} days)", LoadReport.Seconds(nightly),
            "within the night (8 h)", nightly < TimeSpan.FromHours(8));
        report.Add("Attendance (GHR-01)", "Nightly run per employee", LoadReport.Ms(nightly.TotalMilliseconds / w.Options.Employees));
    }

    private static async Task<TimeSpan> TimedJobAsync(JobRig jobs, string job, object parameters, LoadWorld w)
    {
        var id = await jobs.QueueAsync(job, parameters, company: w.Company, actor: w.Hr, requestedBy: w.Hr, ct: Ct);
        var watch = Stopwatch.StartNew();
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        watch.Stop();
        Assert.True(await jobs.StatusAsync(id, Ct) == "succeeded", await jobs.DumpAsync(Ct));
        return watch.Elapsed;
    }

    // ------------------------------------------------------------------ approvals inbox

    /// <summary>1,000 regularization requests entered by HR for the people one manager leads (S1.30a, line manager first), then that manager's inbox and counts.</summary>
    private static async Task InboxAsync(AccessHarness a, LoadWorld w, LoadReport report)
    {
        var (from, to) = w.Options.Inbox;
        var people = await EmploymentsAsync(a, w, from, to);
        var day = w.Today.AddDays(-1);
        var failures = new ConcurrentBag<string>();
        var watch = Stopwatch.StartNew();
        await Parallel.ForEachAsync(people, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (employment, ct) =>
        {
            var asked = await a.PostAsync(w.Hr, "/api/hrm/attendance/regularization-requests", new { employmentId = employment, workDate = LoadGenerator.Iso(day), requestedOut = LoadGenerator.At(day, "18:00"), reason = "Load test: the gate reader was down" }, ct);
            if (asked.Status != HttpStatusCode.Accepted)
            {
                failures.Add(asked.Body);
            }
        });
        watch.Stop();
        Assert.True(failures.IsEmpty, string.Join("\n", failures.Take(3)));
        report.Add("Approvals", $"{people.Count:N0} requests submitted (8 at a time)", LoadReport.Seconds(watch.Elapsed) + $" ({LoadReport.Ms(watch.Elapsed.TotalMilliseconds / people.Count)} each)");
        var (inbox, last) = await Timing.RepeatAsync(() => a.GetAsync(w.ManagerUser, "/api/wf/inbox", Ct), 20);
        Assert.True(last.Status == HttpStatusCode.OK, last.Body);
        var (counts, c) = await Timing.RepeatAsync(() => a.GetAsync(w.ManagerUser, "/api/wf/inbox/counts", Ct), 20);
        Assert.True(c.Status == HttpStatusCode.OK, c.Body);
        var open = await a.ScalarAsync<long>("select count(*) from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_type = 'hrm.regularization' and t.status = 'pending'", Ct);
        Assert.True(open >= people.Count, $"{open} open tasks");
        report.Add("Approvals", $"Inbox of the manager with {open:N0} open tasks: median / p95", $"{LoadReport.Ms(inbox.MedianMs)} / {LoadReport.Ms(inbox.P95Ms)}", "p95 under 2 s", inbox.P95Ms < PageTargetMs);
        report.Add("Approvals", "Inbox counts: median / p95", $"{LoadReport.Ms(counts.MedianMs)} / {LoadReport.Ms(counts.P95Ms)}", "p95 under 2 s", counts.P95Ms < PageTargetMs);
    }

    private static async Task<List<Guid>> EmploymentsAsync(AccessHarness a, LoadWorld w, int from, int to)
    {
        await using var c = await a.OwnerAsync(null, Ct);
        await using var command = new Npgsql.NpgsqlCommand("select md5($1 || ':e:' || g)::uuid from generate_series($2, $3) g", c);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = w.Options.Seed });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = from });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = to });
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    // ------------------------------------------------------------------ pages: reports, dashboards, lists (NFR-01, standard page p95 under 2 s)

    /// <summary>
    /// Every report and tile of the report catalogue (S1.51), the attendance dashboard, the workspaces and the main lists, as HR with scope all asks for them (a page of
    /// 100): 20 timed calls after a warm-up each. The ten slowest are named. With a run, its payroll reports and result list.
    /// </summary>
    private static async Task PagesAsync(AccessHarness a, LoadWorld w, LoadReport report, Guid? run)
    {
        var c = w.Company;
        var month = $"from={LoadGenerator.Iso(w.Pay.Period.Start)}&to={LoadGenerator.Iso(w.Pay.Period.End)}";
        var pages = new List<(string Name, string Path, Guid User)>();
        if (run is { } r)
        {
            foreach (var code in new[] { "register", "component_summary", "bank_advice", "department_costing", "cost_centre_costing", "employer_cost", "headcount_reconciliation", "tax_summary", "statutory_summary" })
            {
                pages.Add(("payroll report " + code, $"/api/hrm/payroll-reports/{code}?runId={r}&limit=100", w.Hr));
            }

            pages.Add(("monthly tie-out of the company (S1.83f)", $"/api/hrm/payroll-tie-out?companyId={c}&month={w.Pay.Period.End:yyyy-MM}", w.Hr));
            pages.Add(("payroll run results, a page of 200 (the run page since S1.52b)", $"/api/hrm/pay-runs/{r}/results?limit=200&offset=0", w.Pay.Manager));
            pages.Add(("payroll run results (the whole run, unpaged; no screen asks for it since S1.52b)", $"/api/hrm/pay-runs/{r}/results", w.Pay.Manager));
            pages.Add(("payroll run summary", $"/api/hrm/pay-runs/{r}/summary", w.Pay.Manager));
            pages.Add(("payroll run variance (largest 200)", $"/api/hrm/pay-runs/{r}/variance", w.Pay.Manager));
        }
        else
        {
            pages.Add(("HR dashboard (six tiles)", $"/api/hrm/hr-dashboard?companyId={c}", w.Hr));
            foreach (var code in new[] { "employee_master", "strength", "movements", "celebrations", "document_expiry", "expiries" })
            {
                pages.Add(("HR report " + code, $"/api/hrm/hr-reports/{code}?companyId={c}&limit=100", w.Hr));
            }

            pages.Add(("HR report employee_master, search", $"/api/hrm/hr-reports/employee_master?companyId={c}&search=L0123&limit=100", w.Hr));
            foreach (var code in new[] { "balance_summary", "leave_taken", "pending_requests" })
            {
                pages.Add(("leave report " + code, $"/api/hrm/leave/reports/{code}?companyId={c}&limit=100", w.Hr));
            }

            foreach (var code in new[] { "muster_daily", "muster_monthly", "absenteeism", "late_early", "punch_log", "device_sync", "exception_ageing" })
            {
                pages.Add(("attendance report " + code, $"/api/hrm/attendance/reports/{code}?companyId={c}&{month}&limit=100", w.Hr));
            }

            pages.Add(("attendance dashboard", $"/api/hrm/attendance/dashboard?companyId={c}", w.Hr));
            pages.Add(("attendance exceptions", $"/api/hrm/attendance/exceptions?companyId={c}&limit=100", w.Hr));
            pages.Add(("allowance report", $"/api/hrm/comp/allowance-report?companyId={c}&limit=100", w.Hr));
            pages.Add(("HR workspace", "/api/hrm/workspaces/hr", w.Hr));
            pages.Add(("payroll workspace", "/api/hrm/workspaces/payroll", w.Hr));
            pages.Add(("employee list (generated, page of 50)", "/api/hrm/employments?limit=50", w.Hr));
            pages.Add(("people list, search", "/api/hrm/persons?search=Person%201234&limit=50", w.Hr));
            pages.Add(("loans outstanding", $"/api/hrm/loan-reports/outstanding?companyId={c}", w.Hr));
            pages.Add(("one employee's month of days", $"/api/hrm/employments/{w.Templates[0]}/attendance-days?{month}", w.Hr));
            pages.Add(("pay runs list", $"/api/hrm/pay-runs?companyId={c}", w.Pay.Manager));
        }

        var results = new List<(string Name, Timing Timing, HttpStatusCode Status)>();
        foreach (var (name, path, user) in pages)
        {
            var (timing, last) = await Timing.RepeatAsync(() => a.GetAsync(user, path, Ct), 20);
            results.Add((name, timing, last.Status));
            Assert.True(last.Status == HttpStatusCode.OK, $"{name}: {path} answered {last.Status} {last.Body[..Math.Min(400, last.Body.Length)]}");
        }

        var area = run is null ? "Pages (NFR-01)" : "Payroll pages (NFR-01)";
        foreach (var (name, timing, _) in results.OrderByDescending(x => x.Timing.P95Ms).Take(10))
        {
            report.Add(area, $"{name}: median / p95", $"{LoadReport.Ms(timing.MedianMs)} / {LoadReport.Ms(timing.P95Ms)}", "p95 under 2 s", timing.P95Ms < PageTargetMs);
        }

        var rest = results.OrderByDescending(x => x.Timing.P95Ms).Skip(10).ToList();
        if (rest.Count > 0)
        {
            report.Add(area, $"the other {rest.Count} pages: largest p95", LoadReport.Ms(rest.Max(x => x.Timing.P95Ms)), "p95 under 2 s", rest.All(x => x.Timing.P95Ms < PageTargetMs));
        }
    }

    // ------------------------------------------------------------------ payroll (GHR-01, FR-HRM-PAY-34) and isolation under load (NFR-09)

    private static async Task<Guid> PayrollAsync(AccessHarness a, LoadWorld w, LoadReport report, Neighbour probe)
    {
        var rig = w.Pay;
        var lanes = Setting("ERP_LOAD_PAY_LANES");
        var chunk = Setting("ERP_LOAD_PAY_CHUNK");
        if (lanes is { } n)
        {
            await rig.SettingAsync("hrm.pay.max_parallel_chunks", n);
        }

        if (chunk is { } size)
        {
            await rig.SettingAsync("hrm.pay.chunk_size", size);
        }

        var run = await rig.RunAsync();

        // B's people at work while A is quiet, just before A's calculation (the same caches and the same data at rest): their p95 is the reference (Q3).
        var idle = await probe.SampleAsync(200);
        report.Add("Isolation (NFR-09, Q3)", "Neighbour B, A quiet: p95 of its requests", LoadReport.Ms(idle.P95Ms) + $" (median {LoadReport.Ms(idle.MedianMs)}, {idle.Count} requests)");
        var times = new List<(string Stage, TimeSpan Time)>();
        async Task<T> TimedAsync<T>(string stage, Func<Task<T>> action)
        {
            var t = Stopwatch.StartNew();
            var answer = await action();
            times.Add((stage, t.Elapsed));
            return answer;
        }

        // The calculation, with neighbour B working (and probing A) until it ends. A marker file tells the manual workflow that the payroll has started, so it
        // runs the tenant-isolation shard against the same server now (review S1.52 finding 6).
        if (Environment.GetEnvironmentVariable("ERP_LOAD_MARKER") is { Length: > 0 } marker)
        {
            await File.WriteAllTextAsync(marker, "payroll", Ct);
        }

        var calculating = TimedAsync("calculation", async () =>
        {
            var asked = await rig.AskAsync(run);
            await using var jobs = await rig.JobsAsync();
            await jobs.RunUntilIdleAsync(jobs.Worker(slots: Math.Max(4, lanes ?? 2), perTenant: Math.Max(2, lanes ?? 2)), Ct); // enough slots for every lane (review S1.52 finding 5)
            await PayRunRig.AssertNoFailedLaneAsync(jobs, rig.Company);
            return asked.GetProperty("lanes").GetInt32();
        });
        var loaded = await probe.WhileAsync(calculating);
        var usedLanes = await calculating;
        var summary = await rig.SummaryAsync(run);
        Assert.Equal("calculated", summary.GetProperty("status").GetString());
        Assert.Equal(w.Options.Employees, summary.GetProperty("employeeCount").GetInt32());

        var validated = await TimedAsync("validation", () => a.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct));
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var variance = await TimedAsync("variance report (largest 200)", () => a.GetAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/variance", Ct));
        Assert.True(variance.Status == HttpStatusCode.OK, variance.Body);
        var reviewed = await TimedAsync("review", () => a.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/review", new { }, Ct));
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var task = await a.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, run);
        var approved = await TimedAsync("approval", () => a.PostAsync(w.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct));
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var locked = await TimedAsync("lock and finalize (loan recoveries, event)", () => a.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/lock", null, Ct));
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal((long)w.Options.Employees, await a.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status = 'locked'", Ct, run));

        // Every employee paid; the loan installment recovered for every borrower; income tax worked out from the history's year to date.
        Assert.Equal((long)w.Options.Employees, await a.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and net > 0", Ct, run));
        var borrowers = await a.ScalarAsync<long>("select count(*) from hrm.loans l join hrm.employments e on e.id = l.employment_id where e.company_id = $1", Ct, w.Company);
        Assert.Equal(borrowers, await a.ScalarAsync<long>("select count(*) from hrm.loan_installments i join hrm.pay_result_lines l on l.id = i.pay_result_line_id join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1", Ct, run));

        var total = times.Aggregate(TimeSpan.Zero, (s, t) => s + t.Time);
        var scaled = PayrollTarget * Math.Max(1.0, w.Options.Employees / 10_000.0);
        foreach (var (stage, time) in times)
        {
            report.Add("Payroll (GHR-01, PAY-34)", $"{stage}, {w.Options.Employees:N0} employees", LoadReport.Seconds(time) + $" ({time.TotalMilliseconds / w.Options.Employees:0.00} ms each)");
        }

        report.Add("Payroll (GHR-01, PAY-34)", $"All stages, {w.Options.Employees:N0} employees, lanes {usedLanes}, chunk {chunk?.ToString(CultureInfo.InvariantCulture) ?? "default"}", LoadReport.Seconds(total),
            $"under {scaled.TotalMinutes:0} min (15 min per 10,000)", total < scaled);
        var traceBytes = await a.ScalarAsync<long>("select coalesce(sum(pg_column_size(t.trace)), 0) from hrm.pay_traces t join hrm.pay_results r on r.id = t.result_id where r.pay_run_id = $1", Ct, run);
        var snapshotBytes = await a.ScalarAsync<long>("select coalesce(sum(pg_column_size(snapshot)), 0) from hrm.pay_run_employees where pay_run_id = $1", Ct, run);
        report.Add("Payroll (GHR-01, PAY-34)", "stored per employee and month: snapshot / trace", $"{snapshotBytes / 1024.0 / w.Options.Employees:0.0} KiB / {traceBytes / 1024.0 / w.Options.Employees:0.0} KiB");

        report.Add("Isolation (NFR-09, Q3)", $"Neighbour B during A's calculation: p95 of {loaded.Timing.Count} requests", LoadReport.Ms(loaded.Timing.P95Ms) + $" (median {LoadReport.Ms(loaded.Timing.MedianMs)})",
            $"within {NeighbourFactor} x idle p95 ({LoadReport.Ms(idle.P95Ms * NeighbourFactor)})", loaded.Timing.P95Ms <= idle.P95Ms * NeighbourFactor);
        report.Add("Isolation (NFR-09, invariant 10)", "Cross-customer probes during the load (B asks for A's records and the reverse): answers that crossed", $"{loaded.Crossed} of {loaded.Probes}", "none", loaded.Crossed == 0 && loaded.Probes > 0);
        return run;
    }

    private static int? Setting(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    /// <summary>The neighbour's people at work (their own employee list, attendance dashboard, pay runs, HR dashboard, own profile), and the probes across customers.</summary>
    private sealed class Neighbour(AccessHarness a, AccessHarness b, LoadWorld wa, LoadWorld wb)
    {
        private int _probes;
        private int _crossed;

        private string[] Paths =>
        [
            "/api/hrm/employments?limit=50", $"/api/hrm/attendance/dashboard?companyId={wb.Company}", $"/api/hrm/pay-runs?companyId={wb.Company}",
            $"/api/hrm/hr-dashboard?companyId={wb.Company}", "/api/kernel/me",
        ];

        /// <summary>At least <paramref name="count"/> requests (in turn over the paths), with one probe across customers per round.</summary>
        public async Task<Timing> SampleAsync(int count)
        {
            var samples = new List<double>();
            for (var i = 0; samples.Count < count; i++)
            {
                samples.Add(await OneAsync(i));
                if (i % Paths.Length == 0)
                {
                    await ProbeAsync();
                }
            }

            return Timing.Of(samples);
        }

        /// <summary>Requests one after another until <paramref name="load"/> ends.</summary>
        public async Task<(Timing Timing, int Probes, int Crossed)> WhileAsync(Task load)
        {
            var samples = new List<double>();
            _probes = 0;
            _crossed = 0;
            for (var i = 0; !load.IsCompleted || samples.Count < 20; i++)
            {
                samples.Add(await OneAsync(i));
                if (i % Paths.Length == 0)
                {
                    await ProbeAsync();
                }
            }

            await load;
            return (Timing.Of(samples), _probes, _crossed);
        }

        private async Task<double> OneAsync(int i)
        {
            var path = Paths[i % Paths.Length];
            var t = Stopwatch.StartNew();
            var answer = await b.GetAsync(wb.Hr, path, Ct);
            var ms = t.Elapsed.TotalMilliseconds;
            Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {answer.Status} {answer.Body}");
            if (path.StartsWith("/api/hrm/employments", StringComparison.Ordinal))
            {
                Cross(wa.Templates.Concat(new[] { wa.Manager }).Any(id => answer.Body.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)));
            }

            return ms;
        }

        /// <summary>B asks on its own host for A's employee and A's payroll run; B's token is shown to A's host; A asks for B's employee. Only "not found" or "not signed in" is right.</summary>
        private async Task ProbeAsync()
        {
            Cross((await b.GetAsync(wb.Hr, $"/api/hrm/employments/{wa.Templates[0]}", Ct)).Status != HttpStatusCode.NotFound);
            Cross((await b.GetAsync(wb.Hr, $"/api/hrm/pay-runs/{wa.HistoryRun}/summary", Ct)).Status != HttpStatusCode.NotFound);
            Cross((await a.GetAsync(wa.Hr, $"/api/hrm/employments/{wb.Templates[0]}", Ct)).Status != HttpStatusCode.NotFound);
            using var client = TenancyFixture.Client(a.App, TenancyFixture.HostOf(a.Code), b.Token(wb.Hr));
            using var response = await client.GetAsync(new Uri($"/api/hrm/employments/{wa.Templates[0]}", UriKind.Relative), Ct);
            Cross(response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound or HttpStatusCode.Forbidden));
        }

        private void Cross(bool crossed)
        {
            _probes++;
            if (crossed)
            {
                _crossed++;
            }
        }
    }

    // ------------------------------------------------------------------ environment and sizes

    private static async Task SizesAsync(AccessHarness a, LoadReport report, string when = "after generation")
    {
        await using var c = await LoadGenerator.AdministratorAsync(a.Fixture, a.Code);
        await using var command = new Npgsql.NpgsqlCommand("""
            select pg_size_pretty(pg_database_size(current_database())),
                   (select count(*) from hrm.attendance_days), (select count(*) from hrm.attendance_events), (select count(*) from hrm.pay_results), (select count(*) from hrm.pay_result_lines)
            """, c);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        report.Add("Data", $"Customer database {when}", $"{reader.GetString(0)}; {reader.GetInt64(1):N0} day results, {reader.GetInt64(2):N0} punches, {reader.GetInt64(3):N0} pay results, {reader.GetInt64(4):N0} pay lines");
        await reader.CloseAsync();

        // S1.52b (CR-130 c, R-527): a day result's size as stored, and what its explanation would take in the full form (a sample of 10,000 current rows).
        await using var sizes = new Npgsql.NpgsqlCommand("""
            select coalesce(avg(pg_column_size(d.*)), 0)::bigint, coalesce(avg(pg_column_size(d.explanation)), 0)::bigint, coalesce(avg(pg_column_size(hrm.attendance_explanation(d.explanation))), 0)::bigint,
                   count(*) filter (where d.explanation -> 'v' = '2'::jsonb), count(*),
                   pg_size_pretty(pg_total_relation_size('hrm.attendance_month_totals')), (select count(*) from hrm.attendance_month_totals)
            from (select * from hrm.attendance_days where superseded_at is null limit 10000) d
            """, c);
        await using var read = await sizes.ExecuteReaderAsync(Ct);
        await read.ReadAsync(Ct);
        report.Add("Data", $"Day result row {when} (sample of {read.GetInt64(4):N0}, {read.GetInt64(3):N0} compact)",
            $"{read.GetInt64(0):N0} bytes a row; explanation {read.GetInt64(1):N0} bytes stored, {read.GetInt64(2):N0} bytes in the full form");
        report.Add("Data", $"Monthly totals {when}", $"{read.GetInt64(6):N0} rows, {read.GetString(5)}");
    }

    private static async Task<string> EnvironmentAsync(AccessHarness a)
    {
        var cpu = File.Exists("/proc/cpuinfo") ? (await File.ReadAllLinesAsync("/proc/cpuinfo", Ct)).FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim() : null;
        await using var c = await LoadGenerator.AdministratorAsync(a.Fixture, a.Code);
        await using var command = new Npgsql.NpgsqlCommand("""
            select version(), string_agg(name || '=' || setting || coalesce(unit, ''), ', ' order by name) from pg_settings
            where name in ('shared_buffers', 'work_mem', 'effective_cache_size', 'maintenance_work_mem', 'max_connections', 'max_wal_size', 'synchronous_commit', 'random_page_cost', 'jit')
            """, c);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
#if DEBUG
        const string build = "Debug";
#else
        const string build = "Release";
#endif
        return $"Environment: {Environment.ProcessorCount} logical processors ({cpu ?? "unknown"}), {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1073741824.0:0.0} GiB memory, {Environment.OSVersion}, .NET {Environment.Version} ({build} build); "
            + $"API hosts, worker and PostgreSQL on the same machine; {reader.GetString(0).Split(" on ")[0]}; settings {reader.GetString(1)}. Measured {DateTime.UtcNow:yyyy-MM-dd} (UTC).";
    }
}
