#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// The map of attendance events and the attendance dashboard at 10,000 employees (slice S1.64c "Rules and checks": dashboard and map for 10,000 employees under the 2-second
/// target at the reference size; report <c>docs/performance/S1.64-location.md</c>). A customer of its own (the load harness) with the location rig, then 10,000 copies of the
/// rig's employee, each with today's phone punch and its evidence (the sealed position copied, so it opens with the customer's key), one in ten with an open location
/// exception. As S1.30b and S1.51b do (R-579), the check is the bounded number of database commands per answer (the time is written to the output and to the report, it
/// depends on the machine); the map's answer is capped at 5,000 points (R-971).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
public sealed class LocationPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const int Employees = 10_000;
    private const int MostCommands = 25;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        await LocationRig.LicenseAsync(fx, _h.Code);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Trait("Requirement", "FR-HRM-ATT-67")]
    [Trait("Requirement", "FR-HRM-ATT-69")]
    [Trait("Requirement", "FR-HRM-ATT-75")]
    [Fact]
    public async Task FR_HRM_ATT_67_69_S164c_the_map_and_the_dashboard_answer_10000_employees_from_a_bounded_number_of_commands()
    {
        var r = await LocationRig.CreateAsync(_h);
        var punch = await r.PunchAsync("in", LocationRig.North(20m));
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        var eventId = LocationRig.EventOf(punch);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var load = Stopwatch.StartNew();
        await CloneAsync(r, eventId, tag);
        load.Stop();

        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.PostAsync(hr, LocationRig.Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        var day = r.FirstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var timings = new List<string> { $"load {load.Elapsed.TotalSeconds:0.0}s for {Employees} employees" };
        using var counter = new CommandCounter(await DatabaseAsync());
        foreach (var (label, user, path) in new[]
        {
            ("map site", r.Org.Hr, $"{LocationRig.Root}/location-map?companyId={r.Org.Company}&date={day}&precision=site"),
            ("map grid", hr, $"{LocationRig.Root}/location-map?companyId={r.Org.Company}&date={day}"),
            ("map exact", hr, $"{LocationRig.Root}/location-map?companyId={r.Org.Company}&date={day}&precision=exact"),
            ("map range 7 days", hr, $"{LocationRig.Root}/location-map?companyId={r.Org.Company}&from={r.FirstDay.AddDays(-6):yyyy-MM-dd}&to={day}&precision=site"),
            ("dashboard", r.Org.Hr, $"/api/hrm/attendance/dashboard?companyId={r.Org.Company}"),
            ("location report", r.Org.Hr, $"/api/hrm/attendance/reports/location_sites?companyId={r.Org.Company}&limit=100"),
        })
        {
            await _h.GetAsync(user, path, Ct); // the first call of a query shape compiles it
            var before = counter.Count;
            var watch = Stopwatch.StartNew();
            var answer = await _h.GetAsync(user, path, Ct);
            watch.Stop();
            var commands = counter.Count - before;
            Assert.True(answer.Status == HttpStatusCode.OK, label + ": " + answer.Body[..Math.Min(400, answer.Body.Length)]);
            timings.Add($"{label} {watch.ElapsedMilliseconds} ms, {commands} commands, {answer.Body.Length / 1024} KB");
            Assert.True(commands is >= 1 and <= MostCommands, $"{label} sent {commands} commands; {string.Join("; ", timings)}");
            if (label.StartsWith("map", StringComparison.Ordinal))
            {
                Assert.True(answer.Json.GetProperty("truncated").GetBoolean(), label + " is capped"); // 10,001 people punched today: the answer stops at 5,000 points
                Assert.Equal(5000, answer.Json.GetProperty("points").GetArrayLength());
            }
        }

        TestContext.Current.SendDiagnosticMessage("S1.64c load: " + string.Join("; ", timings));
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "s164c-load.txt"), string.Join("\n", timings), Ct);
    }

    private async Task<string> DatabaseAsync()
    {
        await using var connection = await _h.OwnerAsync(null, Ct);
        return connection.Database;
    }

    /// <summary>Copies of the rig's employee and of today's phone punch with its evidence (every column as the application wrote it), with new keys; one in ten with an open exception.</summary>
    private async Task CloneAsync(LocationRig r, Guid eventId, string tag)
    {
        var full = r.Employment;
        var statements = new[]
        {
            $"""
            insert into hrm.persons
            select x.* from hrm.persons t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object('id', md5('{tag}p' || g)::uuid, 'person_no', 'LP{tag}' || g)) x
            where t.id = (select person_id from hrm.employments where id = '{full}')
            """,
            $"""
            insert into hrm.employments
            select x.* from hrm.employments t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}e' || g)::uuid, 'person_id', md5('{tag}p' || g)::uuid,
                     'employee_no', 'LE{tag}' || g, 'user_ref', null, 'previous_employment_id', null)) x
            where t.id = '{full}'
            """,
            $"""
            insert into hrm.employment_assignments
            select x.* from hrm.employment_assignments t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid)) x
            where t.id = (select id from hrm.employment_assignments where employment_id = '{full}' order by valid_from limit 1)
            """,
            $"""
            insert into hrm.attendance_events
            select x.* from hrm.attendance_events t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.attendance_events, to_jsonb(t) || jsonb_build_object('id', md5('{tag}v' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                     'idempotency_key', 'LP{tag}' || g, 'is_exception', g % 10 = 0)) x
            where t.id = '{eventId}'
            """,
            $"""
            insert into hrm.location_evidence
            select x.* from hrm.location_evidence t, generate_series(1, {Employees}) g,
                 lateral jsonb_populate_record(null::hrm.location_evidence, to_jsonb(t) || jsonb_build_object('id', md5('{tag}l' || g)::uuid, 'event_id', md5('{tag}v' || g)::uuid,
                     'employment_id', md5('{tag}e' || g)::uuid, 'result', case when g % 10 = 0 then 'outside' else 'inside' end,
                     'network_status', case when g % 7 = 0 then 'offline' else 'online' end)) x
            where t.event_id = '{eventId}'
            """,
            $"""
            insert into hrm.attendance_exceptions (id, company_id, employment_id, work_date, kind, status, event_id, event_date, severity, route, distance_m, reason,
                created_at, created_by, updated_at, updated_by, row_version)
            select md5('{tag}x' || g)::uuid, t.company_id, md5('{tag}e' || g)::uuid, t.event_date, 'outside_fence', 'open', md5('{tag}v' || g)::uuid, t.event_date, 'low', null, 150, null,
                   t.created_at, t.created_by, t.created_at, t.created_by, 1
            from hrm.location_evidence t, generate_series(10, {Employees}, 10) g
            where t.event_id = '{eventId}'
            """,
            "analyze hrm.persons, hrm.employments, hrm.employment_assignments, hrm.attendance_events, hrm.location_evidence, hrm.attendance_exceptions",
        };
        await using var connection = await _h.OwnerAsync(null, Ct);
        foreach (var sql in statements)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 900 };
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    /// <summary>Counts the commands the Npgsql driver sends to one database (as the S1.30b performance test does).</summary>
    private sealed class CommandCounter : IDisposable
    {
        private readonly ActivityListener _listener;
        private int _count;

        public CommandCounter(string database)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    var name = activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name");
                    if (string.Equals(name as string, database, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _count);
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public int Count => Volatile.Read(ref _count);

        public void Dispose() => _listener.Dispose();
    }
}
