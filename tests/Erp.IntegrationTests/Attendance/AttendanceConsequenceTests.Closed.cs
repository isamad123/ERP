using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.Attendance;

/// <summary>
/// Deductions for lateness of a closed month (G7, B25, R-3760, R-3761; FR-HRM-ATT-13, FR-XM-26, FR-XM-32): a correction counts the whole calendar month again and gives back what is no longer due, dated on
/// the first day of the next open month; a deduction can be waived after closing, as an adjustment; the closed month itself never changes. Money: the people CLOCK of the year simulation (<c>YearCycle/YearScript.Corrections.cs</c>) and <c>RetroUnitTests</c>.
/// </summary>
public sealed partial class AttendanceConsequenceTests
{
    /// <summary>Lateness beyond one day a month takes half a day of leave each time; three late days, so two deductions. The leave balance starts at 10.</summary>
    private async Task<(Org O, Guid Type, Guid Employment, Guid User, DateOnly[] Days)> LateWeekAsync(string frequency = "monthly", string? weekStartsOn = null)
    {
        var policy = Base();
        policy["latePenalty"] = new { allowedPerMonth = 1, action = "leave", leaveTypeCode = "CLP", leaveUnits = 0.5m };
        var o = await OrgAsync(policy, frequency, weekStartsOn);
        var type = await LeaveTypeAsync(o, "CLP");
        var (employment, user) = await HireAsync(o);
        var opening = await _h.PostAsync(o.Hr, $"{Employments}/{employment}/leave-ledger", new { leaveTypeId = type, kind = "opening", quantity = 10, entryDate = Iso(o.Monday.AddDays(-20)), reason = "Opening" }, Ct);
        Assert.True(opening.Status == HttpStatusCode.Created, opening.Body);
        var days = Enumerable.Range(0, 3).Select(o.Monday.AddDays).ToArray();
        await RosterAsync(o, employment, WorkingDays(days));
        foreach (var d in days)
        {
            await PunchAsync(o, employment, d, "09:25", "18:30");
        }

        await ProcessAsync(o, employment, days[0], days[2]);
        Assert.Equal(9m, await BalanceAsync(employment, type));
        return (o, type, employment, user!.Value, days);
    }

    /// <summary>Closes the attendance of the pay period that holds the day.</summary>
    private Task CloseAsync(Org o, DateOnly day) => _h.ExecAsync(
        "update hrm.attendance_periods set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = created_by where pay_group_id = $1 and period_start <= $2 and period_end >= $2", Ct, o.PayGroup, day);

    private Task<DateOnly> NextOpenAsync(Org o, DateOnly after) => _h.ScalarAsync<DateOnly>("""
        select min(p.start_date) from hrm.pay_periods p where p.pay_group_id = $1 and p.start_date > $2
          and not exists (select 1 from hrm.attendance_periods a where a.pay_period_id = p.id and a.status = 'locked')
        """, Ct, o.PayGroup, after);

    private static object Correction(Guid employment, DateOnly day, string result, int late = 0) =>
        new { employmentId = employment, kind = "attendance", reason = "The door reader was wrong", days = new[] { new { date = Iso(day), result, lateMinutes = late } } };

    private async Task<Guid> CorrectAsync(Org o, Guid employment, DateOnly day, string result, int late = 0)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1)); // the newest correction of a day counts
        var asked = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments", Correction(employment, day, result, late), Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await DecideAsync(o, asked);
        return asked.Json.GetProperty("id").GetGuid();
    }

    private async Task DecideAsync(Org o, Answer asked, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var approved = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{await TaskOfAsync(asked)}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == expected, approved.Body);
    }

    private Task<string> PenaltiesAsync(Guid employment) => _h.ScalarAsync<string>(
        "select coalesce(string_agg(work_date::text || ':' || minutes || ':' || status || ':' || (leave_reversal_id is not null), '|' order by work_date, created_at), '') from hrm.attendance_penalties where employment_id = $1", Ct, employment);

    private Task<string> BackAsync(Guid employment) => _h.ScalarAsync<string>("""
        select coalesce(string_agg(p.work_date::text || '>' || l.entry_date || ':' || l.quantity, '|' order by p.work_date), '')
        from hrm.leave_ledger l join hrm.leave_ledger u on u.id = l.reverses_entry_id join hrm.attendance_penalties p on p.leave_entry_id = u.id
        where l.employment_id = $1 and l.kind = 'usage_reversal' and l.leave_year = u.leave_year
        """, Ct, employment);

    private Task<string> NoticesAsync(string type, Guid adjustment) =>
        _h.ScalarAsync<string>("select coalesce(string_agg(payload::text, '|'), '') from hrm.outbox_messages where event_type = $1 and aggregate_id = $2", Ct, type, adjustment);

    [Fact]
    public async Task G7_FR_HRM_ATT_13_FR_XM_26_a_correction_of_a_closed_month_counts_the_lateness_of_the_whole_month_again_and_gives_leave_back_in_the_next_open_month()
    {
        var (o, type, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);
        var before = await PenaltiesAsync(employment);
        Assert.Equal($"{Iso(days[1])}:25:applied:false|{Iso(days[2])}:25:applied:false", before);

        // The first day was not late at all: it carries no deduction itself, but the second day is now the one late day the month allows.
        var impact = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments/impact", Correction(employment, days[0], "present"), Ct);
        Assert.True(impact.Status == HttpStatusCode.OK, impact.Body);
        Web.WebAnswers.Same("adjustment-impact", impact.Json, "kind", "action", "result", "role", "modules", "status"); // the page is tested with this answer (R-3441)
        var back = Assert.Single(impact.Json.GetProperty("givenBack").EnumerateArray().ToList());
        Assert.Equal((Iso(days[1]), "late", "leave", 0, "CLP", 0.5m, true), (back.GetProperty("workDate").GetString(), back.GetProperty("kind").GetString(), back.GetProperty("action").GetString(),
            back.GetProperty("minutesLeft").GetInt32(), back.GetProperty("leaveTypeCode").GetString(), back.GetProperty("leaveQuantity").GetDecimal(), back.GetProperty("possible").GetBoolean()));
        Assert.Equal(9m, await BalanceAsync(employment, type)); // looking changes nothing

        var first = await CorrectAsync(o, employment, days[0], "present");
        var on = await NextOpenAsync(o, days[0]);
        Assert.Equal($"{Iso(days[1])}>{Iso(on)}:0.5000", (await BackAsync(employment)).Replace(":0.500000", ":0.5000", StringComparison.Ordinal).Replace(":0.50|", ":0.5000|", StringComparison.Ordinal));
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.Equal(before, await PenaltiesAsync(employment)); // the closed month keeps its record (FR-XM-26)
        var notice = JsonDocument.Parse(await NoticesAsync("hrm.attendance.penalty_given_back", first)).RootElement;
        Assert.Equal((user, Iso(days[1]), "1"), (notice.GetProperty("user_id").GetGuid(), notice.GetProperty("from_date").GetString(), notice.GetProperty("days").GetString()));

        // The page of the deductions says so, also to the employee, and nobody asks for a waiver of what is given back.
        var left = await _h.GetAsync(user, $"{Employments}/{employment}/attendance-penalties/left?from={Iso(days[0])}&to={Iso(days[2])}", Ct);
        Assert.True(left.Status == HttpStatusCode.OK, left.Body);
        Web.WebAnswers.Same("penalties-left", left.Json, "kind", "minutesLeft");
        var row = Assert.Single(left.Json.GetProperty("items").EnumerateArray().ToList());
        Assert.Equal((Iso(days[1]), 0), (row.GetProperty("workDate").GetString(), row.GetProperty("minutesLeft").GetInt32()));
        var gone = await _h.PostAsync(user, $"/api/hrm/attendance/penalties/{row.GetProperty("penaltyId").GetGuid()}/waiver", new { reason = "Too late" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.attendance.penalty.not_waivable"), (gone.Status, gone.Text("title")));

        // Fewer minutes on the third day: still due, only for less; no leave moves. More minutes than recorded never make a deduction larger.
        await CorrectAsync(o, employment, days[2], "late", 15);
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.Equal($"{Iso(days[1])}:0|{Iso(days[2])}:15", await LeftAsync(user, employment, days));
        await CorrectAsync(o, employment, days[2], "late", 90);
        Assert.Equal($"{Iso(days[1])}:0", await LeftAsync(user, employment, days));

        // The first day was late after all (R-3823): the page says so before it is sent, and the leave is taken again the way it was given back, once.
        impact = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments/impact", Correction(employment, days[0], "late", 25), Ct);
        Web.WebAnswers.Same("adjustment-impact-again", impact.Json, "kind", "action", "result", "role", "modules", "status");
        var again = Assert.Single(impact.Json.GetProperty("takenAgain").EnumerateArray().ToList());
        Assert.Equal((Iso(days[1]), "leave", 25, 0.5m, true), (again.GetProperty("workDate").GetString(), again.GetProperty("action").GetString(), again.GetProperty("minutesLeft").GetInt32(),
            again.GetProperty("leaveQuantity").GetDecimal(), again.GetProperty("possible").GetBoolean()));
        Assert.Empty(impact.Json.GetProperty("givenBack").EnumerateArray());
        var late = await CorrectAsync(o, employment, days[0], "late", 25);
        Assert.Equal(9m, await BalanceAsync(employment, type));
        Assert.Equal($"usage:{Iso(on)}:-0.5", await LastEntryAsync(employment));
        Assert.Equal(before, await PenaltiesAsync(employment));
        Assert.Equal("", await NoticesAsync("hrm.attendance.penalty_given_back", late));
        notice = JsonDocument.Parse(await NoticesAsync("hrm.attendance.penalty_taken_again", late)).RootElement;
        Assert.Equal((user, Iso(days[1]), "1"), (notice.GetProperty("user_id").GetGuid(), notice.GetProperty("from_date").GetString(), notice.GetProperty("days").GetString()));

        // Late by other minutes: nothing new is due, nothing is taken twice. On time once more: it comes back once more, and never more than was taken.
        await CorrectAsync(o, employment, days[0], "late", 40);
        Assert.Equal(9m, await BalanceAsync(employment, type));
        await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.Equal($"usage_reversal:{Iso(on)}:0.5", await LastEntryAsync(employment));

        // What the earlier corrections gave back is not told again: the second day on time as well gives only the third day's deduction back.
        var third = await CorrectAsync(o, employment, days[1], "present");
        Assert.Equal(10m, await BalanceAsync(employment, type));
        notice = JsonDocument.Parse(await NoticesAsync("hrm.attendance.penalty_given_back", third)).RootElement;
        Assert.Equal((Iso(days[2]), Iso(days[2]), "1"), (notice.GetProperty("from_date").GetString(), notice.GetProperty("to_date").GetString(), notice.GetProperty("days").GetString()));
    }

    private Task<string> LastEntryAsync(Guid employment) =>
        _h.ScalarAsync<string>("select kind || ':' || entry_date || ':' || trim_scale(quantity) from hrm.leave_ledger where employment_id = $1 order by created_at desc, id desc limit 1", Ct, employment);

    private Task CloseLeaveYearAsync(Org o, Guid type, int year) => _h.ExecAsync("""
        insert into hrm.leave_year_end_runs (id, company_id, leave_year, status, summary, created_at, created_by, updated_at, updated_by, row_version)
        values (gen_random_uuid(), $1, $2, 'applied', jsonb_build_object('types', jsonb_build_array(jsonb_build_object('leaveTypeId', $3::text))), now(), $4, now(), $4, 1)
        """, Ct, o.Company, year, type, o.Hr);

    private async Task<string> LeftAsync(Guid user, Guid employment, DateOnly[] days)
    {
        var left = await _h.GetAsync(user, $"{Employments}/{employment}/attendance-penalties/left?from={Iso(days[0])}&to={Iso(days[^1])}", Ct);
        Assert.True(left.Status == HttpStatusCode.OK, left.Body);
        return string.Join('|', left.Json.GetProperty("items").EnumerateArray().Select(x => $"{x.GetProperty("workDate").GetString()}:{x.GetProperty("minutesLeft").GetInt32()}"));
    }

    [Fact]
    public async Task G7_FR_HRM_ATT_13_FR_XM_26_FR_XM_32_a_deduction_of_a_closed_month_is_waived_through_an_adjustment_that_somebody_else_approves()
    {
        var (o, type, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);
        var before = await PenaltiesAsync(employment);
        var penalty = await _h.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2", Ct, employment, days[1]);

        var asked = await _h.PostAsync(user, $"/api/hrm/attendance/penalties/{penalty}/waiver", new { reason = "Flood on the road" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var adjustment = asked.Json.GetProperty("id").GetGuid();
        Assert.Equal("penalty_waiver|submitted|Flood on the road", await _h.ScalarAsync<string>("select kind || '|' || status || '|' || reason from hrm.attendance_adjustments where id = $1", Ct, adjustment));
        var again = await _h.PostAsync(o.Hr, $"/api/hrm/attendance/penalties/{penalty}/waiver", new { reason = "again" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.attendance.adjustment.waiting"), (again.Status, again.Text("title")));
        var waiting = await _h.GetAsync(user, $"{Employments}/{employment}/attendance-penalties/left?from={Iso(days[0])}&to={Iso(days[2])}", Ct);
        Assert.Equal((Iso(days[1]), "late"), waiting.Json.GetProperty("waiting").EnumerateArray().Select(x => (x.GetProperty("workDate").GetString(), x.GetProperty("kind").GetString())).Single());
        var task = await TaskOfAsync(asked);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.Equal(9m, await BalanceAsync(employment, type));

        // The page of the adjustment shows the person deciding what would come back.
        var page = await _h.GetAsync(o.Approver, $"/api/hrm/attendance/adjustments/{adjustment}", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        Web.WebAnswers.Same("adjustment-waiver", page.Json, "kind", "action", "result", "status");
        Assert.Equal((Iso(days[1]), 0), page.Json.GetProperty("givenBack").EnumerateArray().Select(x => (x.GetProperty("workDate").GetString(), x.GetProperty("minutesLeft").GetInt32())).Single());

        await DecideAsync(o, asked);
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.StartsWith($"{Iso(days[1])}>{Iso(await NextOpenAsync(o, days[0]))}:0.5", await BackAsync(employment), StringComparison.Ordinal);
        Assert.Equal(before, await PenaltiesAsync(employment));
        // A waived day still counts among the late days of the month: the third day stays due, and its own deduction can be waived too.
        Assert.Equal($"{Iso(days[1])}:0", await LeftAsync(user, employment, days));

        // The waiver is asked for where the deduction stands; nobody makes one on the page of the adjustments, whatever their rights.
        var direct = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments", new { employmentId = employment, kind = "penalty_waiver", reason = "x", days = new[] { new { date = Iso(days[2]) } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, direct.Status);
        Assert.Contains("errors.hrm.attendance.adjustment.kind", direct.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G7_FR_HRM_ATT_13_FR_HRM_LVE_10_leave_of_a_closed_leave_year_is_not_given_back_and_HR_is_told()
    {
        var (o, type, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);
        var year = await _h.ScalarAsync<int>("select distinct leave_year from hrm.leave_ledger where employment_id = $1 and kind = 'usage'", Ct, employment);

        // Asked for while the leave year was open; it closes before the decision: the waiver would give nothing back, so it is refused in words and stays undecided.
        var waits = await _h.PostAsync(user, $"/api/hrm/attendance/penalties/{await _h.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2", Ct, employment, days[1])}/waiver", new { reason = "Flood" }, Ct);
        Assert.True(waits.Status == HttpStatusCode.Accepted, waits.Body);
        await CloseLeaveYearAsync(o, type, year);
        var task = await TaskOfAsync(waits);
        var late = await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.Contains("errors.hrm.attendance.penalty.leave_year_closed", late.Body, StringComparison.Ordinal);
        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.attendance_adjustments where id = $1", Ct, waits.Json.GetProperty("id").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Approver, $"/api/wf/tasks/{task}/reject", new { comment = "too late" }, Ct)).Status);
        Assert.Equal(9m, await BalanceAsync(employment, type));

        var penalty = await _h.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2", Ct, employment, days[2]);
        var waiver = await _h.PostAsync(user, $"/api/hrm/attendance/penalties/{penalty}/waiver", new { reason = "Flood" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.attendance.penalty.leave_year_closed"), (waiver.Status, waiver.Text("title")));

        var impact = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments/impact", Correction(employment, days[0], "present"), Ct);
        Assert.False(Assert.Single(impact.Json.GetProperty("givenBack").EnumerateArray().ToList()).GetProperty("possible").GetBoolean());
        var adjustment = await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal(9m, await BalanceAsync(employment, type));
        Assert.Equal("", await NoticesAsync("hrm.attendance.penalty_given_back", adjustment));
        var notice = JsonDocument.Parse(await NoticesAsync("hrm.attendance.penalty_leave_kept", adjustment)).RootElement;
        Assert.Equal((Iso(days[1]), $"/time/adjustments/{adjustment}"), (notice.GetProperty("from_date").GetString(), notice.GetProperty("link").GetString()));
    }

    [Fact]
    public async Task G7_FR_HRM_ATT_13_with_weekly_pay_the_open_days_of_the_same_calendar_month_follow_a_correction_of_its_closed_days_and_never_get_one_deduction_more()
    {
        var (o, type, employment, _, days) = await LateWeekAsync("weekly", "wednesday"); // weeks from Wednesday: Monday and Tuesday lie in one pay period, Wednesday in the next
        await CloseAsync(o, days[0]);
        Assert.False(await _h.ScalarAsync<bool>("select status = 'locked' from hrm.attendance_periods where pay_group_id = $1 and period_start <= $2 and period_end >= $2", Ct, o.PayGroup, days[2]));

        // Both closed days were on time: Wednesday is now the first late day of the month. Its own row, in an open period, is cancelled by the engine; Tuesday's, closed, stays and is given back.
        await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.Equal($"{Iso(days[1])}:25:applied:false|{Iso(days[2])}:25:applied:false", await PenaltiesAsync(employment));
        await CorrectAsync(o, employment, days[1], "present");
        Assert.Equal(10m, await BalanceAsync(employment, type));
        Assert.Equal($"{Iso(days[1])}:25:applied:false|{Iso(days[2])}:25:cancelled:true", await PenaltiesAsync(employment));

        // Working the open day out again keeps it so. A closed day corrected back to late makes the open one due again, as it was at first; the closed days never take leave twice.
        await ProcessAsync(o, employment, days[2], days[2]);
        Assert.Equal(10m, await BalanceAsync(employment, type));
        await CorrectAsync(o, employment, days[0], "late", 25);
        Assert.Equal(9.5m, await BalanceAsync(employment, type));
        Assert.Equal(1, await CountAsync("select count(*) from hrm.attendance_penalties where employment_id = $1 and status = 'applied' and work_date = $2", employment, days[2]));
    }
}
