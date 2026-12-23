#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Sync;
using Erp.IntegrationTests.Tasks;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Load;

/// <summary>
/// The Release 1.1 load and scale test (slice S1.76c, finding 8; NFR-10, and NFR-01, NFR-02 and NFR-09 of spec 06a section 31.2 for the phone): what 1.1 added, on the S1.52 synthetic customer
/// (<see cref="LoadGenerator"/>, sizes from <c>ERP_LOAD_EMPLOYEES</c>) with a registered phone for every employee (<see cref="Release11World"/>), beside a small neighbour customer on the same server.
/// In order: a thousand phones that were off for the night synchronise at once (queued actions, some sent twice because the answer was lost, the status of each item, the delta, the first screens);
/// photographs go up in pieces and resume after a cut; a phone sends 100 queued events; ten thousand phone punches with positions arrive at a shift start, first as fast as the server takes them, then
/// at the pace NFR-02 names while the neighbour works; two thousand tasks are worked; an announcement reaches everybody's phone; the reports, dashboards and lists of 1.1 and the recruiter's screens
/// at 50,000 applications answer; the portable export, the comparison with the old payroll system and a masked test copy are made. The register gives a target for some of these and none for others:
/// a measure without one is reported for the product owner's ruling, never given a pass line here (slice finding 8). The test fails on a missed target after writing the report. Manual workflow only
/// (<c>Suite=Load</c>); <c>ERP_LOAD_ONLY</c> (names from <see cref="Scenarios"/>, comma separated) runs some of the scenarios.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Load")]
public sealed partial class Release11LoadTests(TenancyFixture fx)
{
    private const double PageTargetMs = 2_000;
    private const double PunchTargetMs = 3_000;
    private const double MapTargetMs = 3_000;
    private const double NeighbourFactor = 1.5;
    private static readonly TimeSpan PeakTarget = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan QueueTarget = TimeSpan.FromSeconds(60);
    private static readonly string[] Scenarios = ["sync", "uploads", "queue", "punches", "tasks", "push", "pages", "recruitment", "export", "parallel", "copy"];

    private AccessHarness _a = null!;
    private Release11World _r = null!;
    private LoadNeighbour _neighbour = null!;
    private LoadReport _report = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LoadWorld W => _r.W;

    private Release11Sizes Sizes => _r.Sizes;

    /// <summary>What happens, to the test's output and, with <c>ERP_LOAD_REPORT</c>, to a log beside the report (a stopped scenario's whole error is there).</summary>
    private static void Log(string text)
    {
        TestContext.Current.SendDiagnosticMessage("S1.76c " + text);
        if (Environment.GetEnvironmentVariable("ERP_LOAD_REPORT") is { Length: > 0 } file)
        {
            File.AppendAllText(Path.ChangeExtension(file, "1.1.log"), text + Environment.NewLine);
        }
    }

    [Fact]
    public async Task S176c_NFR_10_NFR_01_NFR_02_NFR_09_the_release_1_1_scenarios_meet_the_registers_targets_without_slowing_the_neighbour()
    {
        var o = LoadOptions.FromEnvironment();
        var only = Environment.GetEnvironmentVariable("ERP_LOAD_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Scenarios;
        Assert.All(only, name => Assert.Contains(name, Scenarios));
        _report = new LoadReport(o, "1.1");
        _a = await AccessHarness.ForTenantAsync(fx, "ma", ProductionHost.Settings(fx), Release11World.Host);
        var b = await AccessHarness.ForTenantAsync(fx, "mb", ProductionHost.Settings(fx));
        await fx.SetClaimAsync(_a.Code, "addons", new JsonArray("mobile.apps", "platform.environments"), Ct); // before the host's first request: it keeps a customer's licence for 30 seconds
        _a.Clock.Reset();
        b.Clock.Reset();
        var watch = Stopwatch.StartNew();
        var w = await LoadGenerator.BuildAsync(_a, fx, o, Log);
        _report.Add("Data", "Generation of the 1.0 customer", LoadReport.Seconds(watch.Elapsed));
        watch.Restart();
        _r = await Release11World.BuildAsync(_a, fx, w, Log);
        _report.Add("Data", $"What 1.1 adds: {o.Clones:N0} registered phones, {Sizes.TasksAtRest:N0} tasks at rest", LoadReport.Seconds(watch.Elapsed));
        _report.Add("Data", "Data hash of the 1.1 part (same seed, same day: same hash)", "`" + _r.DataHash + "`");
        _neighbour = new LoadNeighbour(_a, b, w, await LoadGenerator.BuildAsync(b, fx, new LoadOptions(200, "nb176", 2)));

        var steps = new (string Name, Func<Task> Run)[]
        {
            ("sync", SyncPeakAsync), ("uploads", UploadsAsync), ("queue", QueueAsync), ("punches", PunchesAsync), ("tasks", TasksAsync), ("push", PushAsync), ("pages", PagesAsync),
            ("recruitment", RecruitmentAsync), ("export", ExportAsync), ("parallel", ParallelRunAsync), ("copy", CopyAsync),
        };
        await using (LiveClock.Start(_a.Clock)) // the phone rate limits count by the minute of the host's clock, so it runs like a real one
        {
            foreach (var (name, run) in steps.Where(s => only.Contains(s.Name, StringComparer.Ordinal)))
            {
                watch.Restart();
                try
                {
                    await run();
                }
                catch (Exception e) when (e is not OutOfMemoryException && !Ct.IsCancellationRequested)
                {
                    // A scenario that stops is a miss of its own; the ones after it still run, so one long run tells everything it can.
                    Log($"scenario {name} stopped: {e}");
                    var why = e.Message.ReplaceLineEndings(" ").Replace('|', '/');
                    _report.Add("Stopped", $"scenario {name}", why[..Math.Min(400, why.Length)], "runs to its end", false);
                }

                Log($"scenario {name}: {watch.Elapsed.TotalSeconds:0.0} s");
                await _report.WriteAsync(await LoadReport.EnvironmentAsync(_a, Ct), Ct); // after every scenario, so a run that stops keeps what it measured
            }
        }

        Assert.True(_report.Misses.Count == 0, "missed targets:\n" + string.Join("\n", _report.Misses));
    }

    // ------------------------------------------------------------------ the morning: phones that were off for the night (NFR-10, NFR-04; FR-KRN-SYN-02, FR-HRM-OFF-03, -05, -06, -10)

    /// <summary>
    /// Every phone was in step last evening; then it was off, the person did four things on it and the server changed 30 of its rows. In the morning they all come back, 32 at a time: each does what the
    /// app does (<c>mobile/packages/api-client/src/coordinator.ts</c>): the policy, the entities, its queue in order, the status of each item, the delta; then the reads of the first screens. One phone
    /// in ten lost the answer of its last action and sends it again. Afterwards the database is asked: one outcome per action, nothing lost, nothing twice.
    /// </summary>
    private async Task SyncPeakAsync()
    {
        const string area = "Morning synchronisation (NFR-10)";
        var n = Sizes.SyncPhones;
        var phones = Enumerable.Range(1, n).Select(_r.Phone).ToArray();
        var tokens = new string[n];
        var pulled = new int[n];
        var first = new ConcurrentBag<double>();
        var watch = Stopwatch.StartNew();
        await ManyAsync(n, 32, async i =>
        {
            var one = Stopwatch.StartNew();
            (tokens[i], pulled[i]) = await PullAsync(phones[i], null);
            first.Add(one.Elapsed.TotalMilliseconds);
        });
        Assert.All(pulled, rows => Assert.Equal(Release11Sizes.OldNotes, rows));
        var full = Timing.Of([.. first]);
        _report.Add(area, $"First full pull of {Release11Sizes.OldNotes} rows, {n:N0} phones (32 at a time): all / one phone median / p95", $"{LoadReport.Seconds(watch.Elapsed)} / {LoadReport.Ms(full.MedianMs)} / {LoadReport.Ms(full.P95Ms)}");

        await _a.ExecAsync("""
            insert into ntf.in_app_items (id, user_id, event_code, title, body, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), u, 'test.note', 'Night note ' || i, 'body', $2 - make_interval(mins => i), u, $2 - make_interval(mins => i), u, 1 from unnest($1::uuid[]) u cross join generate_series(1, $3) i
            """, Ct, phones.Select(p => p.User).ToArray(), _a.Clock.UtcNow.AddHours(-1), Release11Sizes.NightNotes);

        var evening = LoadGenerator.At(W.Today.AddDays(-1), "18:00"); // between the shifts' punches, so the punch is nobody's second one
        var whole = new ConcurrentBag<double>();
        var actions = new ConcurrentBag<double>();
        var pages = new ConcurrentBag<double>();
        var screens = new ConcurrentBag<double>();
        var unchanged = 0;
        var resent = 0;
        watch.Restart();
        await ManyAsync(n, 32, async i =>
        {
            var phone = phones[i];
            var task = _r.SyncTask(phone.Number);
            var one = Stopwatch.StartNew();
            Good(await phone.GetAsync("/api/kernel/mobile/policy"));
            Good(await phone.GetAsync("/api/sync/entities"));
            var queue = new (string Key, Func<string, Task<PhoneAnswer>> Send)[]
            {
                ($"night-{phone.Number}-out", k => phone.PunchAsync(W.Company, "out", 20m, k, evening)),
                ($"night-{phone.Number}-ack", k => phone.CommandAsync($"/api/hrm/tasks/{task}/acknowledge", new { }, k, evening.AddMinutes(30))),
                ($"night-{phone.Number}-start", k => phone.CommandAsync($"/api/hrm/tasks/{task}/start", new { }, k, evening.AddMinutes(60))),
                ($"night-{phone.Number}-progress", k => phone.CommandAsync($"/api/hrm/tasks/{task}/progress", new { comment = "Read the first meter", workMinutes = 30 }, k, evening.AddMinutes(120))),
            };
            foreach (var (key, send) in queue)
            {
                var sent = await send(key);
                Assert.True((int)sent.Status is >= 200 and < 300, $"{key}: {sent.Status} {sent.Body}");
                actions.Add(sent.Ms);
            }

            if (phone.Number % 10 == 0)
            {
                var again = await queue[^1].Send(queue[^1].Key);
                Assert.True(again.Replayed, $"the second copy of {queue[^1].Key} was not answered from its receipt: {again.Status} {again.Body}");
                Interlocked.Increment(ref resent);
            }

            var receipts = await phone.GetAsync("/api/sync/receipts?" + string.Join("&", queue.Select(q => "key=" + q.Key)));
            Good(receipts);
            var list = receipts.Json.ValueKind == JsonValueKind.Array ? receipts.Json : receipts.Json.GetProperty("receipts");
            Assert.Equal(queue.Length, list.GetArrayLength());
            Assert.All(list.EnumerateArray(), x => Assert.Equal("accepted", x.GetProperty("outcome").GetString()));

            var delta = Stopwatch.StartNew();
            var (_, rows) = await PullAsync(phone, tokens[i]);
            Assert.Equal(Release11Sizes.NightNotes, rows);
            pages.Add(delta.Elapsed.TotalMilliseconds);

            string? tag = null;
            foreach (var path in new[] { "/api/kernel/me", "/api/hrm/me/home", "/api/hrm/my/tasks?limit=50", "/api/hrm/me/attendance/month", "/api/hrm/me/leave/summary", "/api/ntf/centre/items?limit=5" })
            {
                var read = await phone.GetAsync(path);
                Assert.True(read.Status == HttpStatusCode.OK, $"{path}: {read.Status} {read.Body}");
                screens.Add(read.Ms);
                tag = path.StartsWith("/api/hrm/my/tasks", StringComparison.Ordinal) ? read.ETag : tag;
            }

            var same = await phone.GetAsync("/api/hrm/my/tasks?limit=50", tag);
            if (same.Status == HttpStatusCode.NotModified)
            {
                Interlocked.Increment(ref unchanged);
            }

            whole.Add(one.Elapsed.TotalMilliseconds);
        });
        var time = watch.Elapsed;
        var (w1, a1, p1, s1) = (Timing.Of([.. whole]), Timing.Of([.. actions]), Timing.Of([.. pages]), Timing.Of([.. screens]));
        _report.Add(area, $"{n:N0} phones back after the night, 32 at a time (4 queued actions, item status, delta of {Release11Sizes.NightNotes} rows, first screens)", $"{LoadReport.Seconds(time)} ({n / time.TotalMinutes:N0} phones a minute)");
        _report.Add(area, "One phone, everything: median / p95", Two(w1));
        _report.Add(area, "One queued action / one delta pull / one screen read, p95", $"{LoadReport.Ms(a1.P95Ms)} / {LoadReport.Ms(p1.P95Ms)} / {LoadReport.Ms(s1.P95Ms)}");
        _report.Add(area, "An unchanged list asked again is not sent again (304)", $"{unchanged:N0} of {n:N0}", "all", unchanged == n);

        // One outcome per action, nothing lost, nothing twice (OFF-06, NFR-04).
        var kept = await _a.ScalarAsync<long>("select count(*) from itg.client_actions where idempotency_key like 'night-%' and outcome = 'accepted'", Ct);
        var punches = await _a.ScalarAsync<long>("select count(*) from hrm.attendance_events where source = 'mobile'", Ct);
        var started = await _a.ScalarAsync<long>("select count(*) from hrm.tasks where task_no like 'TSK-F-%' and status = 'in_progress'", Ct);
        var comments = await _a.ScalarAsync<long>("select count(*) from hrm.task_activity x join hrm.tasks t on t.id = x.task_id where t.task_no like 'TSK-F-%' and x.comment = 'Read the first meter'", Ct);
        _report.Add(area, $"{n * 4:N0} queued actions, {resent:N0} sent twice: accepted / punches / tasks started / progress notes stored", $"{kept:N0} / {punches:N0} / {started:N0} / {comments:N0}",
            $"{n * 4:N0} / {n:N0} / {n:N0} / {n:N0}: nothing lost, nothing twice", kept == n * 4L && punches == n && started == n && comments == n);
    }

    private static async Task<(string Token, int Rows)> PullAsync(LoadPhone phone, string? token)
    {
        var rows = 0;
        while (true)
        {
            var page = await phone.GetAsync($"/api/sync/{SyncTestSupport.Entity}" + (token is null ? string.Empty : "?token=" + Uri.EscapeDataString(token)));
            Good(page);
            rows += page.Json.GetProperty("rows").GetArrayLength();
            token = page.Json.GetProperty("token").GetString()!;
            if (!page.Json.GetProperty("hasMore").GetBoolean())
            {
                return (token, rows);
            }
        }
    }

    // ------------------------------------------------------------------ uploads that resume (FR-KRN-SYN-07, FR-HRM-OFF-13)

    /// <summary>
    /// A 2 MB photograph per phone, in the server's pieces of 256 KB, 32 phones at a time; every second phone loses its connection after three pieces, asks which are missing, sends one it already sent
    /// again and goes on from there. Every photograph is stored once, whole.
    /// </summary>
    private async Task UploadsAsync()
    {
        const string area = "Resumable uploads";
        var original = TaskRig.Photo();
        var photo = new byte[2 * 1024 * 1024]; // padding after the end of the picture, which the server drops when it cleans it (S1.67a review H1)
        original.CopyTo(photo, 0);
        var sha = Convert.ToHexStringLower(SHA256.HashData(photo));
        var n = Sizes.Uploads;
        var times = new ConcurrentBag<double>();
        var pieces = new ConcurrentBag<double>();
        var completes = new ConcurrentBag<double>();
        var before = await _a.ScalarAsync<long>("select count(*) from doc.files where owner_type = 'hrm.tasks'", Ct);
        await StartedAsync(n);
        var watch = Stopwatch.StartNew();
        await ManyAsync(n, 32, async i =>
        {
            var phone = _r.Phone(i + 1);
            var one = Stopwatch.StartNew();
            var opened = await phone.CommandAsync("/api/sync/uploads", new { ownerType = "hrm.tasks", ownerId = _r.SyncTask(i + 1), fileName = "meter.jpg", documentType = "task_photo", isSensitive = true, size = photo.Length, sha256 = sha }, $"upload-{i:D6}");
            Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
            var id = opened.Json.GetProperty("resultRef").GetString();
            var chunk = (await phone.GetAsync($"/api/sync/uploads/{id}")).Json.GetProperty("chunkSize").GetInt32();
            var count = (photo.Length + chunk - 1) / chunk;
            async Task PieceAsync(int k)
            {
                var bytes = photo.AsSpan(k * chunk, Math.Min(chunk, photo.Length - (k * chunk))).ToArray();
                using var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                var put = await phone.SendAsync(HttpMethod.Put, $"/api/sync/uploads/{id}/chunks/{k}", content, chunkSha: Convert.ToHexStringLower(SHA256.HashData(bytes)));
                Good(put);
                pieces.Add(put.Ms);
            }

            var next = Enumerable.Range(0, count).ToList();
            if (i % 2 == 1)
            {
                foreach (var k in next.Take(3))
                {
                    await PieceAsync(k);
                }

                var missing = (await phone.GetAsync($"/api/sync/uploads/{id}")).Json.GetProperty("missing").EnumerateArray().Select(x => x.GetInt32()).ToList();
                Assert.Equal(next.Skip(3), missing);
                await PieceAsync(2); // its answer was lost: the same piece again changes nothing
                next = missing;
            }

            foreach (var k in next)
            {
                await PieceAsync(k);
            }

            var done = await phone.SendAsync(HttpMethod.Post, $"/api/sync/uploads/{id}/complete");
            Assert.True(done.Status == HttpStatusCode.OK, $"complete: {done.Status} {done.Body}");
            completes.Add(done.Ms);
            times.Add(one.Elapsed.TotalMilliseconds);
        });
        var time = watch.Elapsed;
        var stored = await _a.ScalarAsync<long>("select count(*) from doc.files where owner_type = 'hrm.tasks'", Ct) - before;
        _report.Add(area, $"{n:N0} photographs of 2 MB in pieces, 32 phones at a time, every second one cut off and resumed", $"{LoadReport.Seconds(time)} ({n * 2 / time.TotalSeconds:0.0} MB a second)");
        _report.Add(area, "One photograph, all its pieces: median / p95", Two(Timing.Of([.. times])));
        _report.Add(area, "One piece of 256 KB / putting the file together, scan and store, p95", $"{LoadReport.Ms(Timing.Of([.. pieces]).P95Ms)} / {LoadReport.Ms(Timing.Of([.. completes]).P95Ms)}");
        _report.Add(area, "Photographs stored", $"{stored:N0} of {n:N0}", "each once", stored == n);
    }

    /// <summary>The sync tasks of the first phones in progress, when the sync scenario was not run before.</summary>
    private async Task StartedAsync(int count) =>
        await ManyAsync(count, 16, async i =>
        {
            var phone = _r.Phone(i + 1);
            foreach (var action in new[] { "acknowledge", "start" })
            {
                _ = await phone.CommandAsync($"/api/hrm/tasks/{_r.SyncTask(i + 1)}/{action}", new { }, $"ready-{i}-{action}-{_a.Clock.UtcNow.Ticks}"); // a task already in progress refuses: that is fine
            }
        });

    // ------------------------------------------------------------------ 100 queued events (spec 06a section 31.2, NFR-01: under 60 seconds)

    private async Task QueueAsync()
    {
        const string area = "A long queue (NFR-01)";
        var n = Sizes.QueuePhones;
        await StartedAsync(n);
        var morning = LoadGenerator.At(W.Today.AddDays(-1), "06:45"); // one event every four minutes of yesterday's morning shift, away from the generator's own punches
        var times = new ConcurrentBag<double>();
        await ManyAsync(n, n, async i =>
        {
            var phone = _r.Phone(i + 1);
            var one = Stopwatch.StartNew();
            for (var k = 0; k < Release11Sizes.Queue; k++)
            {
                var at = morning.AddMinutes(4 * k);
                var key = $"queue-{i}-{k}";
                var sent = k % 5 < 2
                    ? await phone.PunchAsync(W.Company, k % 5 == 0 ? "in" : "out", 10m, key, at)
                    : await phone.CommandAsync($"/api/hrm/tasks/{_r.SyncTask(i + 1)}/progress", new { comment = $"Queued note {k}" }, key, at);
                Assert.True((int)sent.Status is >= 200 and < 300, $"{key}: {sent.Status} {sent.Body}");
            }

            times.Add(one.Elapsed.TotalMilliseconds);
        });
        var t = Timing.Of([.. times]);
        var kept = await _a.ScalarAsync<long>("select count(*) from itg.client_actions where idempotency_key like 'queue-%'", Ct);
        _report.Add(area, $"{Release11Sizes.Queue} queued events of one phone (40 punches, 60 task notes), {n} phones at the same time: median / slowest", $"{t.MedianMs / 1000:0.0} s / {t.MaxMs / 1000:0.0} s", "under 60 s", t.MaxMs < QueueTarget.TotalMilliseconds);
        _report.Add(area, "Outcomes kept", $"{kept:N0} of {n * Release11Sizes.Queue:N0}", "one per event", kept == n * (long)Release11Sizes.Queue);
    }

    // ------------------------------------------------------------------ phone punches with a position at a shift start (NFR-02, NFR-01, FR-HRM-ATT-36 to -66)

    /// <summary>
    /// 10,000 phones punch in with a position: one in ten is outside the boundary (a reason, an exception and its review), one in twenty sends its punch twice at the same moment. First as fast as the
    /// server takes them (the capacity), then the punch out at the pace of NFR-02 (10,000 in 15 minutes) for two minutes; the neighbour's people work through both.
    /// </summary>
    private async Task PunchesAsync()
    {
        const string area = "Phone punches with a position (NFR-02)";
        var n = Sizes.Punches;
        var quiet = await QuietAsync();
        var times = new ConcurrentBag<double>();
        var started = _a.Clock.UtcNow;
        var evidenceBefore = await _a.ScalarAsync<long>("select count(*) from hrm.location_evidence", Ct);
        var watch = Stopwatch.StartNew();
        async Task PunchAsync(int i, string direction, string prefix)
        {
            var phone = _r.Phone(i + 1);
            var metres = i % 10 == 3 ? 180m : 20m;
            var key = $"{prefix}-{i:D6}";
            var copies = await Task.WhenAll(Enumerable.Range(0, i % 20 == 0 ? 2 : 1).Select(async _ =>
            {
                var sent = await phone.PunchAsync(W.Company, direction, metres, key);
                while (sent.Status == HttpStatusCode.Conflict && sent.Body.Contains("errors.sync.in_progress", StringComparison.Ordinal))
                {
                    await Task.Delay(200, Ct); // the other copy is still being decided: the app asks again with the same key (mobile-api.md section 2)
                    sent = await phone.PunchAsync(W.Company, direction, metres, key);
                }

                return sent;
            }));
            foreach (var sent in copies)
            {
                Assert.True((int)sent.Status is >= 200 and < 300, $"{key}: {sent.Status} {sent.Body}");
                times.Add(sent.Ms);
            }
        }

        var peak = ManyAsync(n, 64, i => PunchAsync(i, "in", "peak"));
        var loaded = await _neighbour.WhileAsync(peak);
        var time = watch.Elapsed;
        var t = Timing.Of([.. times]);
        _report.Add(area, $"{n:N0} punches in, as fast as they are taken (64 phones at a time), one in twenty sent twice", $"{LoadReport.Seconds(time)} ({n / time.TotalSeconds:0} a second)", "under 15 min (10,000)", time < PeakTarget * Math.Max(1.0, n / 10_000.0));
        _report.Add(area, "One punch at that peak, on the server: median / p95", Two(t), "p95 under 3 s (NFR-01, without the network)", t.P95Ms < PunchTargetMs);
        var events = await _a.ScalarAsync<long>("select count(*) from hrm.attendance_events where source = 'mobile' and received_at >= $1", Ct, started);
        var evidence = await _a.ScalarAsync<long>("select count(*) from hrm.location_evidence", Ct) - evidenceBefore;
        var sealedPositions = await _a.ScalarAsync<long>("select count(*) from hrm.location_evidence where position is not null", Ct);
        var outside = Enumerable.Range(0, n).LongCount(i => i % 10 == 3);
        var exceptions = await _a.ScalarAsync<long>("select count(*) from hrm.attendance_exceptions x join hrm.attendance_events e on e.id = x.event_id where e.received_at >= $1", Ct, started);
        _report.Add(area, "Punches / evidence rows / exceptions with a review stored", $"{events:N0} / {evidence:N0} / {exceptions:N0}", $"{n:N0} / {n:N0} / {outside:N0}: nothing lost, nothing twice",
            events == n && evidence == n && exceptions == outside && sealedPositions >= n);
        Isolation("while the punches come as fast as they are taken", quiet, loaded);

        // The pace NFR-02 names. Open loop: a punch is sent at its moment whether or not the ones before it are answered.
        var pace = 10_000 / 900.0;
        var paced = (int)Math.Min(n, (W.Options.Employees >= 1_000 ? 120 : 10) * pace);
        times.Clear();
        quiet = await QuietAsync();
        var steady = Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            var sent = new List<Task>(paced);
            for (var i = 0; i < paced; i++)
            {
                var wait = TimeSpan.FromSeconds(i / pace) - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, Ct);
                }

                sent.Add(PunchAsync(i, "out", "pace"));
            }

            await Task.WhenAll(sent);
        }, Ct);
        loaded = await _neighbour.WhileAsync(steady);
        t = Timing.Of([.. times]);
        _report.Add(area, $"One punch at the pace of NFR-02 (10,000 in 15 min; {paced:N0} punches out sent): median / p95", Two(t), "p95 under 3 s (NFR-01, without the network)", t.P95Ms < PunchTargetMs);
        Isolation("while the punches come at the pace of NFR-02", quiet, loaded);
    }

    // ------------------------------------------------------------------ task updates (FR-HRM-TFA-25 to -36)

    private async Task TasksAsync()
    {
        const string area = "Task updates";
        var n = Sizes.TrafficTasks;
        var quiet = await QuietAsync();
        var times = new Dictionary<string, ConcurrentBag<double>>(StringComparer.Ordinal) { ["acknowledge"] = [], ["start"] = [], ["progress"] = [], ["submit"] = [] };
        var watch = Stopwatch.StartNew();
        var work = ManyAsync(n, 32, async i =>
        {
            var phone = _r.Phone(_r.TrafficPhone(i + 1));
            var task = _r.TrafficTask(i + 1);
            foreach (var (action, body) in new (string, object)[] { ("acknowledge", new { }), ("start", new { }), ("progress", new { comment = "Half done", workMinutes = 20 }), ("submit", new { summary = "Done", workMinutes = 40 }) })
            {
                var sent = await phone.CommandAsync($"/api/hrm/tasks/{task}/{action}", body, $"work-{i}-{action}");
                Assert.True((int)sent.Status is >= 200 and < 300, $"{action} of {i}: {sent.Status} {sent.Body}");
                times[action].Add(sent.Ms);
            }
        });
        var loaded = await _neighbour.WhileAsync(work);
        var time = watch.Elapsed;
        _report.Add(area, $"{n:N0} tasks taken from assigned to submitted ({n * 4:N0} updates), 32 phones at a time", $"{LoadReport.Seconds(time)} ({n * 4 / time.TotalSeconds:0} updates a second)");
        foreach (var (action, bag) in times)
        {
            _report.Add(area, $"{action}: median / p95", Two(Timing.Of([.. bag])));
        }

        var submitted = await _a.ScalarAsync<long>("select count(*) from hrm.tasks where task_no like 'TSK-F-%' and status = 'submitted' and workflow_instance_id is not null", Ct);
        _report.Add(area, "Submitted tasks waiting for their review", $"{submitted:N0} of {n:N0}", "every one", submitted == n);
        Isolation("while the tasks are worked", quiet, loaded);
    }

    // ------------------------------------------------------------------ shared

    private static void Good(PhoneAnswer answer) => Assert.True(answer.Status == HttpStatusCode.OK, $"{answer.Status} {answer.Body}");

    private static string Two(Timing t) => $"{LoadReport.Ms(t.MedianMs)} / {LoadReport.Ms(t.P95Ms)}";

    private static Task ManyAsync(int count, int atOnce, Func<int, Task> one) =>
        Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = atOnce, CancellationToken = Ct }, async (i, _) => await one(i));

    /// <summary>The neighbour's reference, taken just before each load (ruling Q3: the same caches and data at rest).</summary>
    private Task<Timing> QuietAsync() => _neighbour.SampleAsync(100);

    private void Isolation(string when, Timing quiet, (Timing Timing, int Probes, int Crossed) loaded)
    {
        const string area = "Isolation (NFR-09, Q3)";
        _report.Add(area, $"Neighbour's p95 quiet / {when} ({loaded.Timing.Count:N0} requests)", $"{LoadReport.Ms(quiet.P95Ms)} / {LoadReport.Ms(loaded.Timing.P95Ms)} (median {LoadReport.Ms(quiet.MedianMs)} / {LoadReport.Ms(loaded.Timing.MedianMs)})",
            $"within {NeighbourFactor.ToString(CultureInfo.InvariantCulture)} times", loaded.Timing.P95Ms <= quiet.P95Ms * NeighbourFactor);
        _report.Add(area, $"Answers that crossed customers {when}", $"{loaded.Crossed} of {loaded.Probes}", "none", loaded.Crossed == 0 && loaded.Probes > 0);
    }

    /// <summary>Moves a harness clock with real time while a scenario runs.</summary>
    private sealed class LiveClock : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private LiveClock(TestClock clock) => _loop = Task.Run(async () =>
        {
            var last = Stopwatch.GetTimestamp();
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(50, CancellationToken.None);
                var now = Stopwatch.GetTimestamp();
                clock.Advance(Stopwatch.GetElapsedTime(last, now));
                last = now;
            }
        });

        public static LiveClock Start(TestClock clock) => new(clock);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _loop;
            _stop.Dispose();
        }
    }
}
