#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Environments;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Recruitment;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Load;

/// <summary>The scenarios of the office side of Release 1.1 (slice S1.76c): push fan-out, reports and dashboards, recruitment, the portable export, the payroll comparison and the masked copy.</summary>
public sealed partial class Release11LoadTests
{
    /// <summary>The worker host's schedules the fan-out waits for: the event dispatcher's pass (<c>Events:PollMilliseconds</c>) and the job <c>kernel.push_send</c> (every minute).</summary>
    private static readonly TimeSpan EventTick = TimeSpan.FromSeconds(2), PushTick = TimeSpan.FromMinutes(1);

    // ------------------------------------------------------------------ an announcement to everybody (FR-HRM-ERL-07, FR-HRM-NTF-02, FR-KRN-NTF-08)

    /// <summary>
    /// HR publishes an announcement for the whole company. Measured: the publishing request, the event dispatcher until every person has their notice and their push message is queued, and the push job
    /// until the last message is handed to the provider. The provider is a double that answers after <see cref="LoadPushProvider.DelayMs"/> ms (an assumption, no measurement of Google's service). The
    /// passes are timed one after another; what a person waits is worked out with the worker host's schedules (<see cref="EventTick"/>, <see cref="PushTick"/>).
    /// </summary>
    private async Task PushAsync()
    {
        const string area = "Push fan-out of an announcement";
        await using var jobs = await JobRig.ForExistingAsync(fx, _a.Code, _a.Clock, Ct);
        var provider = jobs.Provider(extra: s =>
        {
            DocumentTestServices.Register(s, _a.FilesRoot);
            LoadPushProvider.Register(s);
        });
        var dispatcher = provider.GetRequiredService<EventDispatcher>();
        var worker = provider.GetRequiredService<JobWorker>();
        var (backlog, backlogTime, _) = await DispatchAsync(dispatcher);
        _report.Add(area, $"Events the scenarios before left waiting ({backlog:N0}), delivered", LoadReport.Seconds(backlogTime));

        var draft = await _a.PostAsync(W.Hr, "/api/hrm/engagement/announcements", new { companyId = W.Company, title = "Office closed on Friday", body = "<p>The office is closed.</p>", audienceRule = new { }, critical = true }, Ct);
        Assert.True((int)draft.Status is >= 200 and < 300, draft.Body);
        var id = draft.Json.GetProperty("id").GetGuid();
        var sentBefore = LoadPushProvider.Sent;
        var quiet = await QuietAsync();
        var watch = Stopwatch.StartNew();
        var published = await _a.PostAsync(W.Hr, $"/api/hrm/engagement/announcements/{id}/publish", null, Ct);
        var publish = watch.Elapsed;
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        var people = await _a.ScalarAsync<long>("select count(*) from hrm.announcement_audience where announcement_id = $1 and user_id is not null", Ct, id);
        _report.Add(area, $"Publishing to {people:N0} people (the request HR waits for)", LoadReport.Seconds(publish));

        (int Events, TimeSpan Time, TimeSpan Wall) dispatched = default;
        var sending = TimeSpan.Zero;
        var runs = 0;
        var wall = TimeSpan.Zero;
        async Task FanOutAsync()
        {
            dispatched = await DispatchAsync(dispatcher);
            while (await _a.ScalarAsync<long>("select count(*) from ntf.outbound_messages where channel = 'push' and status = 'queued'", Ct) > 0)
            {
                await jobs.QueueAsync("kernel.push_send", ct: Ct);
                var one = Stopwatch.StartNew();
                await jobs.RunUntilIdleAsync(worker, Ct);
                runs++;
                sending += one.Elapsed;
                wall += one.Elapsed > PushTick ? one.Elapsed : PushTick;
                Assert.True(runs < 1_000, "the push queue does not empty: " + await jobs.DumpAsync(Ct));
            }
        }

        var loaded = await _neighbour.WhileAsync(FanOutAsync());
        var items = await _a.ScalarAsync<long>("select count(*) from ntf.in_app_items where event_code = 'hrm.announcement.published' and link like '%' || $1", Ct, id.ToString("D"));
        var pushes = LoadPushProvider.Sent - sentBefore;
        _report.Add(area, $"Notices written and push messages queued ({dispatched.Events:N0} events): work / with the worker's 2 s passes", $"{LoadReport.Seconds(dispatched.Time)} / {Minutes(dispatched.Wall)}");
        _report.Add(area, $"Push messages handed over (provider answer assumed {LoadPushProvider.DelayMs} ms): work in {runs:N0} runs / with a run every minute", $"{LoadReport.Seconds(sending)} / {Minutes(wall)}");
        _report.Add(area, "From publishing to the last phone, with the worker's schedules", Minutes(publish + dispatched.Wall + wall));
        _report.Add(area, "Notices / push messages", $"{items:N0} / {pushes:N0}", $"{people:N0} / {people - 1:N0}: one each (one person of the data has no phone)", items == people && pushes >= people - 2 && pushes <= people);
        Isolation("while the announcement goes out", quiet, loaded);
    }

    /// <summary>Passes of the event dispatcher until nothing is left: events, the time worked, and the time with one pass at most every two seconds.</summary>
    private async Task<(int Events, TimeSpan Time, TimeSpan Wall)> DispatchAsync(EventDispatcher dispatcher)
    {
        var (events, time, wall) = (0, TimeSpan.Zero, TimeSpan.Zero);
        while (true)
        {
            var one = Stopwatch.StartNew();
            var outcome = Assert.Single(await dispatcher.DispatchOnceAsync(_a.Code, Ct));
            if (outcome.Error is not null || outcome.Failed > 0)
            {
                Assert.Fail(outcome.Error ?? $"{outcome.Failed} failed: " + await _a.ScalarAsync<string>("select coalesce(max(last_error), 'not an HR event') from hrm.outbox_messages where published_at is null", Ct));
            }

            if (outcome.Delivered == 0)
            {
                return (events, time, wall);
            }

            events += outcome.Delivered;
            time += one.Elapsed;
            wall += one.Elapsed > EventTick ? one.Elapsed : EventTick;
        }
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture) + " min";

    // ------------------------------------------------------------------ reports, dashboards and lists of 1.1 (NFR-01: standard page p95 under 2 s, a map with 1,000 markers under 3 s)

    private async Task PagesAsync()
    {
        var c = W.Company;
        var day = LoadGenerator.Iso(W.Today);
        var plus = $"companyId={c}";
        await _a.PostAsync(_r.HrAdmin, LocationRig.Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        var someone = _r.Employment(7);
        var pages = new List<(string Name, Guid User, string Path)>();

        // Every report of the catalogue that is not one of 1.0's (the 1.0 scenarios time those): asked as its screen asks, for the whole company.
        var catalogue = await _a.GetAsync(W.Hr, "/api/hrm/report-catalogue", Ct);
        Assert.True(catalogue.Status == HttpStatusCode.OK, catalogue.Body);
        var rows = catalogue.Json.GetProperty("entries");
        foreach (var row in rows.EnumerateArray().Where(x => x.GetProperty("kind").GetString() == "report"))
        {
            var code = row.GetProperty("code").GetString()!;
            if (code.StartsWith("tasks.", StringComparison.Ordinal) || code.StartsWith("rec.", StringComparison.Ordinal) || code.StartsWith("erl.", StringComparison.Ordinal) || code.StartsWith("mob.", StringComparison.Ordinal)
                || code.StartsWith("att.location", StringComparison.Ordinal))
            {
                var extra = code == "tasks.employee_activity" ? $"&employmentId={someone}&from={LoadGenerator.Iso(W.Today.AddDays(-365))}&to={day}" : string.Empty;
                pages.Add(("report " + code, W.Hr, $"{row.GetProperty("api").GetString()}?{plus}{extra}"));
            }
        }

        Assert.True(pages.Count >= 20, $"only {pages.Count} reports of 1.1 in the catalogue");
        var definitions = await _a.GetAsync(W.Hr, "/api/hrm/executive/definitions", Ct);
        var tiles = definitions.Json.GetProperty("definitions").EnumerateArray().Select(d => d.GetProperty("code").GetString()!).ToList();
        pages.AddRange(tiles.Select(code => ($"executive tile {code}", W.Hr, $"/api/hrm/executive/dashboard?{plus}&codes={code}")));
        pages.AddRange(
        [
            ("executive drill-down: attendance today by location", _r.Executive, $"/api/hrm/executive/indicators/attendance_today?{plus}&level=location"),
            ("executive drill-down: absenteeism by department", _r.Executive, $"/api/hrm/executive/indicators/absenteeism?{plus}&level=department"),
            ("HR workforce workspace", W.Hr, "/api/hrm/workspaces/hr/workforce"),
            ("HR queues", W.Hr, "/api/hrm/workspaces/hr"),
            ("manager: today, a team of 1,000", W.ManagerUser, "/api/hrm/team/today"),
            ("manager: approvals by kind and age", W.ManagerUser, "/api/wf/inbox/summary"),
            ("HR administrator: inbox with every task review", _r.HrAdmin, "/api/wf/inbox"),
            ("HR administrator: approvals by kind and age", _r.HrAdmin, "/api/wf/inbox/summary"),
            ("attendance dashboard with phone punches", W.Hr, $"/api/hrm/attendance/dashboard?{plus}"),
            ("location exceptions queue", W.Hr, $"/api/hrm/attendance/exceptions?{plus}&limit=100"),
            ("task list, a page of 50", W.Hr, $"/api/hrm/tasks?{plus}&limit=50"),
            ("task list, overdue", W.Hr, $"/api/hrm/tasks?{plus}&overdue=true&limit=50"),
            ("task list, search by employee number", W.Hr, $"/api/hrm/tasks?{plus}&search=L000007&limit=50"),
            ("task map (aggregated)", W.Hr, $"/api/hrm/task-map?{plus}"),
            ("staff directory, search", W.Hr, $"/api/hrm/directory?{plus}&search=Person"),
            ("employee: search", _r.User(7), "/api/hrm/me/search?q=load"),
            ("employee: my announcements", _r.User(7), "/api/hrm/engagement/my/announcements"),
            ("announcements", W.Hr, $"/api/hrm/engagement/announcements?{plus}"),
            ("compliance risk dashboard", W.Hr, "/api/hrm/compliance/risk?companyId=" + c),
            ("leave liability", W.Hr, $"/api/hrm/leave/reports/balance_summary?{plus}&limit=100"),
            ("headcount plans", W.Hr, "/api/hrm/planning/headcount-plans"),
            ("succession", W.Hr, "/api/hrm/planning/succession"),
            ("training budget and cost", W.Hr, "/api/hrm/learning/reports/budget-actual"),
            ("cases", W.Hr, $"/api/hrm/cases?{plus}"),
            ("assets", W.Hr, $"/api/hrm/assets?{plus}"),
            ("phone sync health", W.Pay.Admin, "/api/jobs/sync-health"),
        ]);
        if (await _a.ScalarAsync<Guid?>("select id from hrm.announcements where status = 'published' order by published_at desc limit 1", Ct) is { } announcement)
        {
            pages.Add(("announcement: who has not acknowledged (everybody)", W.Hr, $"/api/hrm/engagement/announcements/{announcement}/tracking"));
        }

        var results = await TimedAsync(pages);
        Report("Pages of 1.1 (NFR-01)", results, 12);

        // The map has its own target; its answer is capped at 5,000 points (R-971), so this is five times the register's 1,000 markers.
        var map = await TimedAsync(
        [
            ("map of today's punches, site precision", W.Hr, $"{LocationRig.Root}/location-map?{plus}&date={day}&precision=site"),
            ("map of today's punches, exact positions (decrypted, logged)", _r.HrAdmin, $"{LocationRig.Root}/location-map?{plus}&date={day}&precision=exact"),
        ]);
        foreach (var (name, timing) in map)
        {
            _report.Add("Maps (NFR-01)", $"{name}: median / p95", Two(timing), "p95 under 3 s (1,000 markers)", timing.P95Ms < MapTargetMs);
        }

        // The executive screen asks for every tile at once; it is complete when the last one answers (S1.69c, R-1398).
        var (screen, _) = await Timing.RepeatAsync(async () =>
        {
            var answers = await Task.WhenAll(tiles.Select(code => _a.GetAsync(W.Hr, $"/api/hrm/executive/dashboard?{plus}&codes={code}", Ct)));
            Assert.All(answers, x => Assert.Equal(HttpStatusCode.OK, x.Status));
            return answers.Length;
        }, 20);
        _report.Add("Pages of 1.1 (NFR-01)", $"executive screen, its {tiles.Count} tiles at once: median / p95 of the last tile", Two(screen), "p95 under 2 s", screen.P95Ms < PageTargetMs);
    }

    private async Task<List<(string Name, Timing Timing)>> TimedAsync(IEnumerable<(string Name, Guid User, string Path)> pages)
    {
        var results = new List<(string, Timing)>();
        foreach (var (name, user, path) in pages)
        {
            var (timing, last) = await Timing.RepeatAsync(() => _a.GetAsync(user, path, Ct), 20);
            Assert.True(last.Status == HttpStatusCode.OK, $"{name}: {path} answered {last.Status} {last.Body[..Math.Min(400, last.Body.Length)]}");
            results.Add((name, timing));
        }

        return results;
    }

    private void Report(string area, List<(string Name, Timing Timing)> results, int named)
    {
        var slowest = results.OrderByDescending(x => x.Timing.P95Ms).ToList();
        foreach (var (name, timing) in slowest.Take(named))
        {
            _report.Add(area, $"{name}: median / p95", Two(timing), "p95 under 2 s", timing.P95Ms < PageTargetMs);
        }

        var rest = slowest.Skip(named).ToList();
        if (rest.Count > 0)
        {
            _report.Add(area, $"the other {rest.Count} pages: largest p95", LoadReport.Ms(rest.Max(x => x.Timing.P95Ms)), "p95 under 2 s", rest.All(x => x.Timing.P95Ms < PageTargetMs));
        }
    }

    // ------------------------------------------------------------------ recruitment at 50,000 applications (S1.66)

    private async Task RecruitmentAsync()
    {
        const string area = "Recruitment at scale (NFR-01)";
        var before = _a.Clock.UtcNow;
        var rig = await PartBRig.CreateAsync(_a); // sets the clock to now
        if (_a.Clock.UtcNow < before)
        {
            _a.Clock.Advance(before - _a.Clock.UtcNow);
        }

        var watch = Stopwatch.StartNew();
        var (_, pool) = await RecruitmentScaleData.CloneAsync(_a, rig, Sizes.Applications, Sizes.Applications / 10);
        _report.Add("Data", $"{Sizes.Applications:N0} applications to one posting, {Sizes.Applications / 10:N0} people in a talent pool", LoadReport.Seconds(watch.Elapsed));
        var results = new List<(string, Timing)>();
        foreach (var (name, call) in RecruitmentScaleData.Calls(_a, rig, pool))
        {
            var (timing, status) = await Timing.RepeatAsync(call, 20);
            Assert.True(status == HttpStatusCode.OK, $"{name}: {status}");
            results.Add((name, timing));
        }

        Report(area, results, 5);
    }

    // ------------------------------------------------------------------ the whole customer as files (S1.74b2, FR-ADM-DAT-09)

    private async Task ExportAsync()
    {
        const string area = "Portable export (FR-ADM-DAT-09)";
        const string root = "/api/itg/portable-exports";
        await using var jobs = await JobRig.ForExistingAsync(fx, _a.Code, _a.Clock, Ct);
        var asked = await _a.PostAsync(W.Hr, root, new { reason = "load test" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _a.PostAsync(W.Pay.Second, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var id = (await _a.GetAsync(W.Hr, root, Ct)).Json.EnumerateArray().First().GetProperty("id").GetGuid();
        var started = await _a.PostAsync(W.Hr, $"{root}/{id}/start", null, Ct);
        Assert.True(started.Status == HttpStatusCode.Accepted, started.Body);
        var quiet = await QuietAsync();
        var worker = jobs.Worker(leaseSeconds: 600, extra: s => DocumentTestServices.Register(s, _a.FilesRoot));
        var watch = Stopwatch.StartNew();
        using var memory = new PeakMemory();
        var loaded = await _neighbour.WhileAsync(Task.Run(() => jobs.RunUntilIdleAsync(worker, Ct), Ct));
        var time = watch.Elapsed;
        var row = (await _a.GetAsync(W.Hr, root, Ct)).Json.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == id);
        Assert.True(row.GetProperty("status").GetString() == "done", row.GetRawText() + await jobs.DumpAsync(Ct));
        var parts = row.GetProperty("parts").EnumerateArray().ToList();
        var bytes = parts.Sum(p => p.GetProperty("size").GetInt64());
        var database = await _a.ScalarAsync<long>("select pg_database_size(current_database())", Ct);
        var exported = await _a.ScalarAsync<decimal>("select coalesce(sum((f->>'rows')::numeric), 0) from itg.portable_exports x, jsonb_array_elements(x.manifest->'files') f where x.id = $1", Ct, id);
        _report.Add(area, $"A database of {database / 1073741824.0:0.0} GB: {exported:N0} rows into {parts.Count} parts of {bytes / 1048576.0:N0} MB together", $"{Minutes(time)} ({(double)exported / time.TotalSeconds:N0} rows a second)", "within the job's time limit (4 h)", time < TimeSpan.FromHours(4));
        _report.Add(area, "Largest growth of the process's memory while it ran", $"{memory.GrowthMb:N0} MB");
        var people = await _a.ScalarAsync<decimal>("select coalesce(sum((f->>'rows')::numeric), 0) from itg.portable_exports x, jsonb_array_elements(x.manifest->'files') f where x.id = $1 and f->>'table' = 'hrm.employments'", Ct, id);
        var stored = await _a.ScalarAsync<long>("select count(*) from hrm.employments", Ct);
        _report.Add(area, "Employments in the files / in the database", $"{people:N0} / {stored:N0}", "equal", people == stored);
        Isolation("while the export runs", quiet, loaded);
    }

    /// <summary>The largest working set of this process while it is alive, sampled five times a second (hosts, worker and test are one process here).</summary>
    private sealed class PeakMemory : IDisposable
    {
        private readonly long _start = Environment.WorkingSet;
        private readonly Timer _timer;
        private long _peak;

        public PeakMemory() => _timer = new Timer(_ => _peak = Math.Max(_peak, Environment.WorkingSet), null, 0, 200);

        public double GrowthMb => Math.Max(0, _peak - _start) / 1048576.0;

        public void Dispose() => _timer.Dispose();
    }

    // ------------------------------------------------------------------ comparison with the old payroll system (S1.62, FR-HRM-PAY-35)

    private async Task ParallelRunAsync()
    {
        const string area = "Payroll comparison (FR-HRM-PAY-35)";
        const string root = "/api/hrm/parallel-runs";
        var basic = await _a.ScalarAsync<string>("""
            select p.code from hrm.compensation_lines l join hrm.compensation_assignments a on a.id = l.assignment_id join hrm.pay_components p on p.id = l.component_id
            where a.employment_id = $1 order by l.amount desc nulls last limit 1
            """, Ct, W.Templates[0]);
        var from = LoadGenerator.Iso(W.Pay.Period.Start.AddDays(-400));
        foreach (var (legacy, target) in new[] { ("BASIC", basic), ("NET", "net") })
        {
            var mapped = await _a.PostAsync(W.Hr, "/api/hrm/parallel-mappings", new { companyId = W.Company, kind = "component", legacyCode = legacy, target, validFrom = from }, Ct);
            Assert.True(mapped.Status == HttpStatusCode.Created, mapped.Body);
        }

        // The old system's file: the same month as the locked run, with one net pay in fifty 500 off.
        var csv = new StringBuilder("EmpNo,Code,Amount\n");
        await using (var c = await _a.OwnerAsync(ct: Ct))
        await using (var command = new Npgsql.NpgsqlCommand("""
            select e.employee_no, r.net, (select l.amount from hrm.pay_result_lines l join hrm.pay_components p on p.id = l.component_id where l.result_id = r.id and p.code = $2 limit 1)
            from hrm.pay_results r join hrm.employments e on e.id = r.employment_id where r.pay_run_id = $1 order by e.employee_no
            """, c))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = W.HistoryRun });
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = basic });
            await using var r = await command.ExecuteReaderAsync(Ct);
            for (var i = 0; await r.ReadAsync(Ct); i++)
            {
                csv.Append(CultureInfo.InvariantCulture, $"{r.GetString(0)},NET,{r.GetDecimal(1) + (i % 50 == 0 ? 500m : 0m)}\n{r.GetString(0)},BASIC,{(r.IsDBNull(2) ? 0m : r.GetDecimal(2))}\n");
            }
        }

        var made = await _a.PostAsync(W.Hr, root, new { payRunId = W.HistoryRun, legacyLabel = "Old system", toleranceAmount = 5m, tolerancePercent = 0.001m }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        using var client = TenancyFixture.Client(_a.App, TenancyFixture.HostOf(_a.Code), _a.Token(W.Hr));
        client.Timeout = TimeSpan.FromMinutes(30);
        using var form = new MultipartFormDataContent { { new StringContent("{\"employeeKey\":\"EmpNo\",\"componentCode\":\"Code\",\"amount\":\"Amount\"}"), "mapping" }, { new StringContent("false"), "preview" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(csv.ToString()));
        file.Headers.ContentType = new MediaTypeHeaderValue("text/csv");
        form.Add(file, "file", "legacy.csv");
        var watch = Stopwatch.StartNew();
        using (var imported = await client.PostAsync(new Uri($"{root}/{id}/import", UriKind.Relative), form, Ct))
        {
            Assert.True((int)imported.StatusCode is >= 200 and < 300, await imported.Content.ReadAsStringAsync(Ct));
        }

        _report.Add(area, $"Import of the old system's {W.Options.Employees * 2:N0} lines", LoadReport.Seconds(watch.Elapsed));
        watch.Restart();
        using (var compared = await client.PostAsync(new Uri($"{root}/{id}/compare", UriKind.Relative), null, Ct))
        {
            Assert.True(compared.StatusCode == HttpStatusCode.OK, await compared.Content.ReadAsStringAsync(Ct));
        }

        _report.Add(area, $"Comparison of {W.Options.Employees:N0} employees", LoadReport.Seconds(watch.Elapsed));
        var off = await _a.ScalarAsync<long>("select count(*) from hrm.parallel_run_differences where parallel_run_id = $1 and class = 'amount_difference'", Ct, id);
        _report.Add(area, "Net pay differences found", $"{off:N0}", $"{(W.Options.Employees + 49) / 50:N0}, the ones put in", off == (W.Options.Employees + 49) / 50);
        Report(area, await TimedAsync([("differences, a page of 100", W.Hr, $"{root}/{id}/differences?limit=100"), ("tolerance report", W.Hr, $"{root}/{id}/report")]), 2);
    }

    // ------------------------------------------------------------------ a masked test copy of the customer (S1.63b, FR-KRN-TEN-05)

    private async Task CopyAsync()
    {
        const string area = "Masked test copy (FR-KRN-TEN-05)";
        var folder = Directory.CreateTempSubdirectory("erp-load-copy-").FullName;
        try
        {
            // The copy is refused when a word of anybody's name is still found anywhere (it fails closed), also when it is an ordinary word of a shift, a loan type or a field rule; the synthetic
            // people are called "Load Person n" with a "Salary account", so they get words no other text holds before the copy (R-1815: a real customer meets this too).
            await using (var c = await LoadGenerator.AdministratorAsync(fx, _a.Code))
            {
                await LoadGenerator.ExecAsync(c, """
                    set session_replication_role = replica;
                    update hrm.persons set first_name = 'Zqfirst' || substr(id::text, 1, 8), last_name = 'Zqlast' || substr(id::text, 1, 8), middle_name = null, father_or_spouse_name = null, name_local = null;
                    update hrm.employee_bank_accounts set account_title = 'Zqtitle' || substr(id::text, 1, 8);
                    update iam.users set display_name = 'Zquser' || substr(id::text, 1, 8) where not is_system;
                    """);
            }

            var progress = new StepTimes();
            var watch = Stopwatch.StartNew();
            var copy = await EnvironmentTests.Service(fx, _a, folder).CreateAsync(fx.Admin, new EnvironmentRequest(_a.Code, "uat", [], "tester@qa.example.test", [], null), progress, Ct);
            var time = watch.Elapsed;
            var database = await _a.ScalarAsync<long>("select pg_database_size(current_database())", Ct);
            _report.Add(area, $"A database of {database / 1073741824.0:0.0} GB copied and masked", Minutes(time));
            _report.Add(area, "of which " + string.Join(" / ", progress.Steps.Select(s => s.Name)), string.Join(" / ", progress.Steps.Select(s => LoadReport.Seconds(s.Time))));
            await using var masked = await fx.OpenTenantAsync(copy.Code, TenantLogins.Owner, Ct);
            var names = await AccessHarness.ScalarAsync<long>(masked, "select count(*) from hrm.persons where last_name like 'Zqlast%'", Ct);
            _report.Add(area, "Original last names left in the copy", $"{names:N0}", "none", names == 0);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class StepTimes : IProvisioningProgress
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();

        public List<(string Name, TimeSpan Time)> Steps { get; } = [];

        public ValueTask StepCompletedAsync(string stepName, CancellationToken cancellationToken)
        {
            Steps.Add((stepName, _watch.Elapsed));
            _watch.Restart();
            return ValueTask.CompletedTask;
        }
    }
}
