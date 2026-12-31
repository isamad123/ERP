#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Attendance;

/// <summary>
/// The standard attendance reports of slice S1.30b (FR-HRM-ATT-19, FR-HRM-RPT-05, FR-HRM-SSP-02, FR-HRM-GHR-06) through the real API pipeline, the real access
/// engine and a real PostgreSQL: each report returns the expected rows and totals for a small dataset processed by the real engine, a manager sees only the
/// team, an employee has no reports, another company's reader sees nothing, and no view or answer has a pay or salary field.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AttendanceReportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Reports = "/api/hrm/attendance/reports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Data(ReportOrg Org, DateOnly Day, Guid Manager, Guid ManagerUser, Guid OnTime, Guid OnTimeUser, Guid Late, Guid Absent, Guid Forgot, Guid Device);

    /// <summary>Three people work 09:00 to 18:00 four days ago: one on time, one late (in at 09:40), one absent; the first two report to the manager. A fourth forgot to punch out three days ago (an open exception).</summary>
    private async Task<Data> SetUpAsync()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-4);
        var (manager, managerUser) = await o.HireAsync("line_manager");
        var (onTime, onTimeUser) = await o.HireAsync(manager: manager);
        var (late, _) = await o.HireAsync(manager: manager);
        var (absent, _) = await o.HireAsync();
        var (forgot, _) = await o.HireAsync();
        foreach (var e in new[] { onTime, late, absent })
        {
            await o.RosterAsync(e, shift, day);
        }

        await o.RosterAsync(forgot, shift, day.AddDays(1));
        await o.PunchAsync(forgot, (ReportOrg.At(day.AddDays(1), "09:01"), "in"));
        await o.ProcessAsync(forgot, day.AddDays(1), day.AddDays(1));

        await o.PunchAsync(onTime, (ReportOrg.At(day, "09:02"), "in"), (ReportOrg.At(day, "18:03"), "out"));
        await o.PunchAsync(late, (ReportOrg.At(day, "09:40"), "in"), (ReportOrg.At(day, "18:00"), "out"));
        foreach (var e in new[] { onTime, late, absent })
        {
            await o.ProcessAsync(e, day, day);
        }

        var location = (Guid)(await _h.RowAsync("org.locations", o.Company, null, Ct))["id"]!;
        var device = (Guid)(await _h.RowAsync("hrm.attendance_devices", o.Company, new Dictionary<string, object?> { ["location_id"] = location, ["status"] = "active", ["last_error"] = "Timed out", ["company_id"] = o.Company }, Ct))["id"]!;
        return new Data(o, day, manager, managerUser, onTime, onTimeUser, late, absent, forgot, device);
    }

    private async Task<JsonElement> ReportAsync(Guid user, Data d, string code, string query = "")
    {
        var answer = await _h.GetAsync(user, $"{Reports}/{code}?companyId={d.Org.Company}{query}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.Clone();
    }

    private static List<JsonElement> Items(JsonElement report) => [.. report.GetProperty("items").EnumerateArray().Select(i => i.Clone())];

    private static string Id(JsonElement item, string name = "employmentId") => item.GetProperty(name).GetGuid().ToString();

    [Fact]
    public async Task G10_FR_HRM_RPT_02_FR_HRM_ATT_18_choosing_a_department_counts_the_people_of_its_sections()
    {
        var o = await ReportOrg.CreateAsync(_h);
        var section = await o.SectionAsync();
        var shift = await o.ShiftAsync("09:00", "18:00");
        var day = o.Today.AddDays(-4);
        var (direct, _) = await o.HireAsync();
        var (below, _) = await o.HireAsync(place: section);
        foreach (var e in new[] { direct, below })
        {
            await o.RosterAsync(e, shift, day);
            await o.PunchAsync(e, (ReportOrg.At(day, "09:00"), "in")); // no way out: an open exception
            await o.ProcessAsync(e, day, day);
        }

        async Task<List<string>> IdsAsync(string url)
        {
            var answer = await _h.GetAsync(o.Hr, url, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. Items(answer.Json).Select(r => Id(r)).Distinct().Order()];
        }

        var department = $"companyId={o.Company}&unitId={o.Place.OrgUnit}";
        var range = $"&from={ReportOrg.Iso(day)}&to={ReportOrg.Iso(day)}";
        var both = new[] { direct.ToString(), below.ToString() }.Order().ToList();
        Assert.Equal(both, await IdsAsync($"{Reports}/muster_daily?{department}{range}"));
        Assert.Equal(both, await IdsAsync($"{Reports}/muster_monthly?{department}{range}"));
        Assert.Equal([below.ToString()], await IdsAsync($"{Reports}/muster_daily?companyId={o.Company}&unitId={section.OrgUnit}{range}"));
        Assert.Equal(both, await IdsAsync($"/api/hrm/hr-reports/employee_master?{department}"));
        Assert.Equal(both, await IdsAsync($"/api/hrm/attendance/exceptions?{department}&status=open"));
        var live = await _h.GetAsync(o.Hr, $"/api/hrm/attendance/dashboard/people?{department}&status=not_scheduled", Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
        Assert.Equal(both, [.. Items(live.Json).Select(r => Id(r)).Order()]);
    }

    [Fact]
    public async Task G10_FR_HRM_ATT_18_FR_HRM_WSP_02_on_a_flexible_shift_the_live_page_counts_late_from_the_core_hours()
    {
        ReportOrg.AvoidMidnight(_h);
        var o = await ReportOrg.CreateAsync(_h);
        // Core hours began five minutes ago (inside the 10 minutes of grace); the shift itself began three hours before them.
        var code = "F" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var now = o.Now;
        var (start, core, end) = (now.AddHours(-3), now.AddMinutes(-5), now.AddHours(3));
        var created = await _h.PostAsync(o.Hr, "/api/hrm/shifts", new
        {
            companyId = o.Company, code, nameI18n = new { en = code, ur = code }, shiftType = "flexible", startTime = ReportOrg.Hhmm(start), endTime = ReportOrg.Hhmm(end),
            coreStart = ReportOrg.Hhmm(core), coreEnd = ReportOrg.Hhmm(now.AddHours(1)), crossesMidnight = end < start, minFullDayMinutes = 1,
        }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var (person, _) = await o.HireAsync();
        await o.RosterAsync(person, created.Json.GetProperty("id").GetGuid(), o.Today);
        await o.PunchAsync(person, (_h.Clock.UtcNow, "in"));

        var live = await _h.GetAsync(o.Hr, $"/api/hrm/attendance/dashboard/people?companyId={o.Company}&status=present", Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
        Assert.Equal("present", Items(live.Json).Single(r => Id(r) == person.ToString()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task S130b_FR_HRM_ATT_19_the_daily_muster_has_one_row_per_person_and_day_with_totals_filters_and_search()
    {
        var d = await SetUpAsync();
        var day = ReportOrg.Iso(d.Day);
        var report = await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}");
        var rows = Items(report);
        Assert.Equal(3, rows.Count);
        Assert.Equal("present", rows.Single(r => Id(r) == d.OnTime.ToString()).GetProperty("result").GetString());
        var late = rows.Single(r => Id(r) == d.Late.ToString());
        Assert.Equal("late", late.GetProperty("result").GetString());
        Assert.Equal(40, late.GetProperty("lateMinutes").GetInt32());
        Assert.Equal("absent", rows.Single(r => Id(r) == d.Absent.ToString()).GetProperty("result").GetString());
        var summary = report.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("result.present").GetInt64());
        Assert.Equal(1, summary.GetProperty("result.late").GetInt64());
        Assert.Equal(1, summary.GetProperty("result.absent").GetInt64());
        Assert.Equal(3, report.GetProperty("total").GetInt64());

        // Filters: result, person, unit, and the search text of the employee number.
        Assert.Equal([d.Absent.ToString()], Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&status=absent")).Select(r => Id(r)));
        Assert.Equal([d.Late.ToString()], Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&employmentId={d.Late}")).Select(r => Id(r)));
        Assert.Equal(3, Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&unitId={d.Org.Place.OrgUnit}")).Count);
        Assert.Empty(Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&unitId={Guid.NewGuid()}")));
        var number = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, d.Late);
        Assert.Equal([d.Late.ToString()], Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&search={number.ToLowerInvariant()}")).Select(r => Id(r)));

        // A page and its continuation.
        var first = await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&limit=2");
        Assert.Equal(2, Items(first).Count);
        Assert.True(first.GetProperty("more").GetBoolean());
        Assert.Single(Items(await ReportAsync(d.Org.Hr, d, "muster_daily", $"&from={day}&to={day}&limit=2&offset=2")));

        // A range that is the wrong way round or longer than a year is refused with the field.
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(d.Org.Hr, $"{Reports}/muster_daily?from={day}&to={ReportOrg.Iso(d.Day.AddDays(-1))}", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(d.Org.Hr, $"{Reports}/muster_daily?from={ReportOrg.Iso(d.Day.AddDays(-400))}&to={day}", Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(d.Org.Hr, $"{Reports}/nothing", Ct)).Status);
    }

    /// <summary>
    /// S1.52 load test finding (R-524): with 24 months at rest the monthly views added up every month before the month filter applied. The monthly reports read the
    /// range functions instead, which give the views' rows for the asked months. Since S1.52b (CR-130 a) the functions read the monthly totals, so no day row
    /// and no partition of the day table is read at all.
    /// </summary>
    [Fact]
    public async Task S152_R_524_FR_HRM_ATT_19_the_monthly_reports_read_only_the_asked_months_and_give_the_views_rows()
    {
        var d = await SetUpAsync();
        var first = new DateOnly(d.Day.Year, d.Day.Month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        foreach (var (function, view) in new[] { ("hrm.rpt_att_muster_monthly_between", "hrm.rpt_att_muster_monthly"), ("hrm.rpt_att_absenteeism_between", "hrm.rpt_att_absenteeism") })
        {
            Assert.True(await _h.ScalarAsync<long>($"select count(*) from {function}($1, $2) where company_id = $3", Ct, first, last, d.Org.Company) > 0);
            Assert.Equal(0L, await _h.ScalarAsync<long>($"""
                select count(*) from (
                  (select * from {function}($1, $2) except all select * from {view} where month = $1)
                  union all
                  (select * from {view} where month = $1 except all select * from {function}($1, $2))) x
                """, Ct, first, last));
            var plan = await _h.ScalarAsync<string>($"explain (format json) select * from {function}($1, $2) where company_id = $3", Ct, first, last, d.Org.Company);
            Assert.Contains("attendance_month_totals", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("attendance_days", plan, StringComparison.Ordinal); // S1.52b: no partition of the day table, the default one included (review S1.52 finding 8)
        }
    }

    /// <summary>
    /// S1.52b (CR-130 a, R-524): the monthly totals are kept by the database in the transaction that writes or supersedes a day. After the engine's first results,
    /// a reprocessed day (absent, then present: the old row superseded and a new one written), a second day of the month, the later of them taken away (the month's
    /// last day worked out again) and the last one taken away (the month removed), the totals equal the current day rows and the report functions equal the views.
    /// </summary>
    [Fact]
    public async Task S152b_R_524_FR_HRM_ATT_19_the_monthly_totals_follow_every_new_and_superseded_day_and_equal_the_views()
    {
        var d = await SetUpAsync();
        var other = d.Day.Day > 1 ? d.Day.AddDays(-1) : d.Day.AddDays(1); // a second past day of the same month
        var first = new DateOnly(d.Day.Year, d.Day.Month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        async Task SameAsync(string when)
        {
            // The totals equal the current day rows of the company's employments, month by month (every counted column, the day count and the last day).
            Assert.True(0L == await _h.ScalarAsync<long>("""
                with days as (
                  select employment_id, date_trunc('month', work_date)::date as month, max(work_date) as last_day, count(*)::int as days,
                         (count(*) filter (where day_type = 'working'))::int as scheduled, (count(*) filter (where result = 'present'))::int as present,
                         (count(*) filter (where result = 'absent'))::int as absent, (count(*) filter (where result = 'late'))::int as late,
                         (count(*) filter (where result = 'incomplete'))::int as incomplete, sum(worked_minutes)::bigint as worked, sum(late_minutes)::bigint as late_min,
                         sum(early_minutes)::bigint as early_min, sum(overtime_minutes)::bigint as overtime
                  from hrm.attendance_days where company_id = $1 and superseded_at is null group by 1, 2),
                totals as (
                  select employment_id, month, last_day, days, scheduled_days, present_days, absent_days, late_days, incomplete_days, worked_minutes, late_minutes,
                         early_minutes, overtime_minutes
                  from hrm.attendance_month_totals where company_id = $1)
                select count(*) from ((select * from days except all select * from totals) union all (select * from totals except all select * from days)) x
                """, Ct, d.Org.Company), when);
            foreach (var (function, view) in new[] { ("hrm.rpt_att_muster_monthly_between", "hrm.rpt_att_muster_monthly"), ("hrm.rpt_att_absenteeism_between", "hrm.rpt_att_absenteeism") })
            {
                Assert.True(0L == await _h.ScalarAsync<long>($"""
                    select count(*) from (
                      (select * from {function}($1, $2) where company_id = $3 except all select * from {view} where month = $1 and company_id = $3)
                      union all
                      (select * from {view} where month = $1 and company_id = $3 except all select * from {function}($1, $2) where company_id = $3)) x
                    """, Ct, first, last, d.Org.Company), when + ": " + function);
            }
        }

        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_month_totals where company_id = $1", Ct, d.Org.Company));
        await SameAsync("after the engine's first results");

        // The absent person comes in after all: the day is processed again, the absent row is superseded and a present one written.
        await d.Org.PunchAsync(d.Absent, (ReportOrg.At(d.Day, "09:00"), "in"), (ReportOrg.At(d.Day, "18:00"), "out"));
        await d.Org.ProcessAsync(d.Absent, d.Day, d.Day);
        Assert.Equal(1, await _h.ScalarAsync<int>("select present_days from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        Assert.Equal(0, await _h.ScalarAsync<int>("select absent_days from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        await SameAsync("after a reprocessed day");

        // A second day of the month for the same person: two days, the later one is the month's last day.
        var shift = await _h.ScalarAsync<Guid>("select shift_id from hrm.attendance_days where employment_id = $1 and superseded_at is null", Ct, d.Absent);
        await d.Org.RosterAsync(d.Absent, shift, other);
        await d.Org.ProcessAsync(d.Absent, other, other);
        var later = d.Day > other ? d.Day : other;
        var earlier = d.Day > other ? other : d.Day;
        Assert.Equal(2, await _h.ScalarAsync<int>("select days from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        Assert.Equal(later, await _h.ScalarAsync<DateOnly>("select last_day from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        await SameAsync("after a second day");

        // The later day is taken away without a newer result (only the superseded mark may change, rules.yaml S1.29a): the last day is worked out again.
        Assert.Equal(1L, await _h.ScalarAsync<long>("with u as (update hrm.attendance_days set superseded_at = now() where employment_id = $1 and work_date = $2 and superseded_at is null returning 1) select count(*) from u", Ct, d.Absent, later));
        Assert.Equal(earlier, await _h.ScalarAsync<DateOnly>("select last_day from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        await SameAsync("after the month's last day was taken away");

        // The last current result of the month goes: the month has no totals any more (as the views have no row).
        Assert.Equal(1L, await _h.ScalarAsync<long>("with u as (update hrm.attendance_days set superseded_at = now() where employment_id = $1 and superseded_at is null returning 1) select count(*) from u", Ct, d.Absent));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_month_totals where employment_id = $1", Ct, d.Absent));
        await SameAsync("after the month's last result was taken away");

        // The totals are derived (review S1.52b finding 5): a statement of its own is refused, even the owner's.
        var someone = await _h.ScalarAsync<Guid>("select employment_id from hrm.attendance_month_totals where company_id = $1 order by employment_id limit 1", Ct, d.Org.Company);
        var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update hrm.attendance_month_totals set present_days = present_days + 1 where employment_id = $1", Ct, someone));
        Assert.Equal("ck_attendance_month_totals_derived", refused.ConstraintName);
        Assert.Equal("ck_attendance_month_totals_derived", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("delete from hrm.attendance_month_totals where employment_id = $1", Ct, someone))).ConstraintName);
        Assert.Equal("ck_attendance_month_totals_derived", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("truncate hrm.attendance_month_totals", Ct))).ConstraintName);

        // A repair script that went around the guard made them wrong; the rebuild of that employment puts them back from the day results.
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await owner.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(owner, "select set_config('hrm.month_totals_rebuild', 'on', true)", Ct);
            await AccessHarness.ExecAsync(owner, "update hrm.attendance_month_totals set present_days = present_days + 5, days = days + 5 where employment_id = $1", Ct, someone);
            await tx.CommitAsync(Ct);
        }

        Assert.NotEqual(0L, await _h.ScalarAsync<long>("""
            select count(*) from hrm.attendance_month_totals t
            where t.employment_id = $1 and t.days <> (select count(*) from hrm.attendance_days d where d.employment_id = t.employment_id and d.superseded_at is null
                                                       and date_trunc('month', d.work_date)::date = t.month)
            """, Ct, someone));
        Assert.True(await _h.ScalarAsync<int>("select hrm.rebuild_attendance_month_totals($1)", Ct, someone) >= 1);
        await SameAsync("after the rebuild of one employment");
    }

    [Fact]
    public async Task S130b_FR_HRM_ATT_19_the_monthly_muster_absenteeism_late_early_punch_log_device_sync_and_exception_ageing_report_the_same_dataset()
    {
        var d = await SetUpAsync();
        var from = ReportOrg.Iso(new DateOnly(d.Day.Year, d.Day.Month, 1));

        var monthly = Items(await ReportAsync(d.Org.Hr, d, "muster_monthly", $"&from={from}&to={ReportOrg.Iso(d.Day)}"));
        Assert.Equal(4, monthly.Count); // the person who forgot to punch out (three days ago) has a row too
        var onTime = monthly.Single(r => Id(r) == d.OnTime.ToString());
        Assert.Equal(1, onTime.GetProperty("presentDays").GetInt64());
        Assert.Equal(0, onTime.GetProperty("absentDays").GetInt64());
        Assert.Equal(1, monthly.Single(r => Id(r) == d.Late.ToString()).GetProperty("lateDays").GetInt64());
        Assert.Equal(1, monthly.Single(r => Id(r) == d.Absent.ToString()).GetProperty("absentDays").GetInt64());
        Assert.Equal(new DateOnly(d.Day.Year, d.Day.Month, 1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), onTime.GetProperty("month").GetString());

        var absent = Items(await ReportAsync(d.Org.Hr, d, "absenteeism", $"&from={from}&to={ReportOrg.Iso(d.Day)}"));
        Assert.Equal([d.Absent.ToString()], absent.Select(r => Id(r)));
        Assert.Equal(1, absent[0].GetProperty("scheduledDays").GetInt64());
        Assert.Equal(100.00m, absent[0].GetProperty("absencePercent").GetDecimal());

        var lateEarly = Items(await ReportAsync(d.Org.Hr, d, "late_early", $"&from={ReportOrg.Iso(d.Day)}&to={ReportOrg.Iso(d.Day)}"));
        Assert.Equal([d.Late.ToString()], lateEarly.Select(r => Id(r)));
        Assert.Equal(40, lateEarly[0].GetProperty("lateMinutes").GetInt32());

        var punches = await ReportAsync(d.Org.Hr, d, "punch_log", $"&from={ReportOrg.Iso(d.Day)}&to={ReportOrg.Iso(d.Day)}");
        Assert.Equal(4, Items(punches).Count);
        Assert.Equal(4, punches.GetProperty("summary").GetProperty("source.hr_entry").GetInt64());
        Assert.Equal(2, Items(await ReportAsync(d.Org.Hr, d, "punch_log", $"&from={ReportOrg.Iso(d.Day)}&to={ReportOrg.Iso(d.Day)}&employmentId={d.Late}")).Count);

        var devices = Items(await ReportAsync(d.Org.Hr, d, "device_sync"));
        var device = devices.Single(r => r.GetProperty("deviceId").GetGuid() == d.Device);
        Assert.Equal("Timed out", device.GetProperty("lastError").GetString());
        Assert.Equal("active", device.GetProperty("status").GetString());
        Assert.False(device.TryGetProperty("credentialsRef", out _));

        var ageing = Items(await ReportAsync(d.Org.Hr, d, "exception_ageing"));
        Assert.NotEmpty(ageing);
        Assert.All(ageing, r => Assert.Equal("open", r.GetProperty("status").GetString()));
        var forgotException = ageing.Single(r => Id(r) == d.Forgot.ToString());
        Assert.Equal("missing_out", forgotException.GetProperty("kind").GetString());
        Assert.Equal(3, forgotException.GetProperty("ageDays").GetInt32());
        Assert.Single(Items(await ReportAsync(d.Org.Hr, d, "exception_ageing", "&minAgeDays=3")));
        Assert.Empty(Items(await ReportAsync(d.Org.Hr, d, "exception_ageing", "&minAgeDays=4")));
        Assert.Single(Items(await ReportAsync(d.Org.Hr, d, "exception_ageing", "&kind=missing_out")));
    }

    [Fact]
    public async Task S130b_FR_HRM_RPT_05_FR_HRM_SSP_02_a_manager_sees_only_the_team_in_every_report_and_an_employee_may_run_none()
    {
        var d = await SetUpAsync();
        var day = ReportOrg.Iso(d.Day);
        var team = Items(await ReportAsync(d.ManagerUser, d, "muster_daily", $"&from={day}&to={day}"));
        Assert.Equal(new[] { d.Late.ToString(), d.OnTime.ToString() }.Order(StringComparer.Ordinal), team.Select(r => Id(r)).Order(StringComparer.Ordinal));
        Assert.Equal(2, Items(await ReportAsync(d.ManagerUser, d, "muster_monthly", $"&from={day}&to={day}")).Count);
        Assert.Equal(4, Items(await ReportAsync(d.ManagerUser, d, "punch_log", $"&from={day}&to={day}")).Count);
        Assert.Equal(5, Items(await ReportAsync(d.Org.Hr, d, "punch_log", $"&from={day}&to={ReportOrg.Iso(d.Day.AddDays(1))}")).Count); // HR also sees the fifth punch, of the person outside the team
        Assert.Empty(Items(await ReportAsync(d.ManagerUser, d, "absenteeism", $"&from={day}&to={day}"))); // the absent person is not on the team
        Assert.Empty(Items(await ReportAsync(d.ManagerUser, d, "exception_ageing"))); // the open exception is the forgetful person's, who is not on the team

        // The employee role has neither the catalogue nor a report; the manager's catalogue lists them.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(d.OnTimeUser, Reports, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(d.OnTimeUser, $"{Reports}/muster_daily", Ct)).Status);
        var catalogue = await _h.GetAsync(d.ManagerUser, Reports, Ct);
        // Thirteen since G35 (corrections, field duty, per day and place); ten since G10 (the overtime report); nine since S1.64c: the catalogue lists by permission, and the two location reports count a whole company, so a team scope gets none of their rows
        // (LocationEvidenceTests proves it with real punches).
        Assert.Equal(13, catalogue.Json.GetProperty("reports").GetArrayLength());
        Assert.Empty(Items(await ReportAsync(d.ManagerUser, d, "location_sites")));
        Assert.Empty(Items(await ReportAsync(d.ManagerUser, d, "location_weeks")));
        Assert.Empty(Items(await ReportAsync(d.ManagerUser, d, "place_days")));

        // A reader whose grant covers another company only sees nothing of this one.
        var other = await _h.CompanyAsync(Ct);
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.attendance_reports.read", "hrm.attendance_days.read", "hrm.attendance_events.read", "hrm.attendance_exceptions.read", "hrm.attendance_devices.read"], [("*", "all")]), other, _h.Today.AddDays(-1), null, Ct);
        foreach (var code in new[] { "muster_daily", "muster_monthly", "absenteeism", "late_early", "punch_log", "device_sync", "exception_ageing", "overtime", "corrections", "field_duty", "place_days" })
        {
            Assert.Empty(Items(await ReportAsync(viewer, d, code, $"&from={day}&to={day}")));
        }
    }

    [Fact]
    public async Task S130b_FR_HRM_GHR_06_FR_HRM_RPT_05_no_attendance_view_and_no_report_column_has_a_pay_or_salary_field()
    {
        var d = await SetUpAsync();
        var columns = await _h.ScalarAsync<string[]>("select array_agg(table_name || '.' || column_name order by table_name, ordinal_position) from information_schema.columns where table_schema = 'hrm' and table_name like 'rpt\\_att\\_%'", Ct);
        Assert.True(columns.Length > 60, "the views exist");
        var forbidden = new[] { "salary", "pay", "wage", "amount", "rate", "ctc", "bonus", "deduction", "allowance", "gross", "net_", "compensation", "bank", "iban", "tax" };
        Assert.All(columns, c => Assert.DoesNotContain(forbidden, f => c.Split('.')[1].Contains(f, StringComparison.OrdinalIgnoreCase)));

        // The answers of every report carry only the columns of the catalogue, none of them a pay field.
        var catalogue = (await _h.GetAsync(d.Org.Hr, Reports, Ct)).Json.GetProperty("reports");
        foreach (var report in catalogue.EnumerateArray())
        {
            Assert.All(report.GetProperty("columns").EnumerateArray().Select(c => c.GetString()!), c => Assert.DoesNotContain(forbidden, f => c.Contains(f, StringComparison.OrdinalIgnoreCase)));
        }

        // The tables the views read are read-only to the application through the views: an insert into a view is refused by the database.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => _h.ExecAsync("insert into hrm.rpt_att_muster (company_id) values (gen_random_uuid())", Ct));
        Assert.Contains("view", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
