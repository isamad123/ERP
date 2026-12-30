using System.Net;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Attendance;

/// <summary>
/// Lateness of a closed month corrected after the employment has ended (R-3818; FR-XM-30, FR-HRM-ATT-13): leave that comes back, or is taken again, goes to the company the leave moved to; where nothing
/// moved it stays, HR is told and the person hears what is so.
/// </summary>
public sealed partial class AttendanceConsequenceTests
{
    /// <summary>The employment moves to another company of the customer today, without an approval; the events are handled. <paramref name="code"/>: the leave type there.</summary>
    private async Task<(Guid Company, Guid Employment, Guid Type)> MoveAsync(Org o, Guid employment, string leave, string code)
    {
        var (admin, second) = (await _h.UserAsync(Ct, null, "tenant_admin"), await _h.UserAsync(Ct, null, "tenant_admin"));
        var there = await _h.CompanyAsync(Ct);
        foreach (var company in new[] { o.Company, there })
        {
            var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        }

        var place = await _h.PlaceAsync(there, Ct);
        var type = await LeaveTypeAsync(o with { Company = there }, code);
        var moved = await _h.PostAsync(o.Hr, $"{Employments}/{employment}/transfer", new
        {
            toCompanyId = there, effectiveDate = Iso(Today), assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer" }, carryOver = new { service = "keep", leave },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        await DrainAsync();
        return (there, moved.Json.GetProperty("id").GetGuid(), type);
    }

    private async Task DrainAsync()
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.Provider().GetRequiredService<EventDispatcher>().DrainAsync(_h.Code, Ct);
    }

    /// <summary>The kinds of notice of an adjustment, with the user of the personal ones.</summary>
    private Task<string> ToldAsync(Guid adjustment) => _h.ScalarAsync<string>("""
        select coalesce(string_agg(replace(event_type, 'hrm.attendance.penalty_', '') || coalesce(':' || (payload->>'user_id'), ''), '|' order by event_type), '')
        from hrm.outbox_messages where aggregate_id = $1 and event_type like 'hrm.attendance.penalty%'
        """, Ct, adjustment);

    private async Task<string> StayedAsync(Org o, Guid employment)
    {
        var page = await _h.GetAsync(o.Hr, $"{Employments}/{employment}/leave-transfer", Ct);
        Assert.True(page.Status == HttpStatusCode.OK, page.Body);
        return string.Join('|', page.Json.GetProperty("afterLastDay").EnumerateArray().Select(x => $"{x.GetProperty("kind").GetString()}:{x.GetProperty("quantity").GetDecimal():0.##}"));
    }

    [Fact]
    public async Task G7_R_3818_FR_XM_30_leave_for_lateness_that_comes_back_after_a_move_goes_to_the_new_company_once_and_so_does_leave_taken_again()
    {
        _h.Clock.ResetClearOfYearStart(40); // leave of a year that is not closed waits for its year end and would not move yet
        var (o, type, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);
        var (_, next, there) = await MoveAsync(o, employment, "carry", "CLP");
        Assert.Equal((0m, 9m), (await BalanceAsync(employment, type), await BalanceAsync(next, there)));

        var back = await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal((0m, 9.5m), (await BalanceAsync(employment, type), await BalanceAsync(next, there)));
        Assert.Equal($"given_back_moved:{user}", await ToldAsync(back)); // one notice, to the person's own sign-in, and nothing left for HR
        Assert.Equal("", await StayedAsync(o, employment));

        // The event delivered again and HR's own postings find nothing more to move.
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            select gen_random_uuid(), now(), event_type, aggregate_type, aggregate_id, payload, headers from hrm.outbox_messages where event_type = 'hrm.employee_separated' and aggregate_id = $1
            """, Ct, employment);
        await DrainAsync();
        Assert.Equal((0m, 9.5m), (await BalanceAsync(employment, type), await BalanceAsync(next, there)));

        // Late after all, and on time after all: it follows each time, the same way.
        var again = await CorrectAsync(o, employment, days[0], "late", 25);
        Assert.Equal((0m, 9m), (await BalanceAsync(employment, type), await BalanceAsync(next, there)));
        Assert.Equal($"taken_again:{user}", await ToldAsync(again));
        await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal((0m, 9.5m), (await BalanceAsync(employment, type), await BalanceAsync(next, there)));
        Assert.Equal("transfer_in:9.5,transfer_out:0", await _h.ScalarAsync<string>(
            "select 'transfer_in:' || trim_scale(sum(quantity) filter (where kind = 'transfer_in')) || ',transfer_out:' || count(*) filter (where kind = 'transfer_out') from hrm.leave_ledger where employment_id = $1", Ct, next));
    }

    [Theory]
    [InlineData("encash")] // paid out at the move: nothing went along
    [InlineData("mapping")] // the type has no match in the new company: it waits for HR
    [InlineData("left")] // no move at all: the person has left
    public async Task G7_R_3818_FR_XM_30_leave_for_lateness_that_cannot_move_stays_and_HR_and_the_person_are_told_so(string how)
    {
        _h.Clock.ResetClearOfYearStart(40); // leave of a year that is not closed waits for its year end and would not move yet
        var (o, type, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);
        (Guid Company, Guid Employment, Guid Type) there = default;
        if (how == "left")
        {
            await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where id = $1", Ct, employment, Today.AddDays(-1));
        }
        else
        {
            there = await MoveAsync(o, employment, how == "encash" ? "encash" : "carry", how == "encash" ? "CLP" : "OTHER");
        }

        var before = await BalanceAsync(employment, type);
        var impact = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments/impact", Correction(employment, days[0], "present"), Ct);
        Assert.True(impact.Json.GetProperty("ended").GetBoolean());
        var back = await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal(before + 0.5m, await BalanceAsync(employment, type));
        Assert.Equal($"given_back_ended:{user}|to_settle", await ToldAsync(back));
        if (how == "left")
        {
            return;
        }

        Assert.Equal(0m, await BalanceAsync(there.Employment, there.Type));
        Assert.Equal("usage_reversal:0.5", await StayedAsync(o, employment));
        if (how == "mapping")
        {
            // HR says which type it becomes there: the day given back goes along with the rest.
            var mapped = await _h.PostAsync(o.Hr, $"{Employments}/{employment}/leave-transfer", new { maps = new[] { new { fromLeaveTypeId = type, toLeaveTypeId = there.Type } } }, Ct);
            Assert.True(mapped.Status == HttpStatusCode.OK, mapped.Body);
            Assert.Equal((0m, 9.5m), (await BalanceAsync(employment, type), await BalanceAsync(there.Employment, there.Type)));
            Assert.Equal("", await StayedAsync(o, employment));
        }
    }

    [Fact]
    public async Task G7_R_3818_FR_HRM_LVE_03_leave_usable_until_a_day_keeps_that_day_when_it_comes_back_in_the_new_company()
    {
        _h.Clock.ResetClearOfYearStart(40); // leave of a year that is not closed waits for its year end and would not move yet
        var (o, type, employment, _, days) = await LateWeekAsync();
        var until = Today.AddDays(200);
        var lot = await _h.PostAsync(o.Hr, $"{Employments}/{employment}/leave-ledger", new { leaveTypeId = type, kind = "grant", quantity = 2, entryDate = Iso(o.Monday.AddDays(-20)), expiresOn = Iso(until), reason = "Carried over" }, Ct);
        Assert.True(lot.Status == HttpStatusCode.Created, lot.Body);
        await CloseAsync(o, days[0]);
        var (_, next, there) = await MoveAsync(o, employment, "carry", "CLP"); // 12 less the 1 taken for lateness, from what runs out first
        Assert.Equal($"10.0>|1.0>{Iso(until)}", await InAsync(next, there));
        await CorrectAsync(o, employment, days[0], "present");
        Assert.Equal($"10.0>|1.5>{Iso(until)}", await InAsync(next, there));
        Assert.Equal(0m, await BalanceAsync(employment, type));
    }

    private Task<string> InAsync(Guid employment, Guid type) => _h.ScalarAsync<string>("""
        select string_agg(round(q, 1) || '>' || coalesce(expires_on::text, ''), '|' order by expires_on nulls first)
        from (select expires_on, sum(quantity) q from hrm.leave_ledger where employment_id = $1 and leave_type_id = $2 and kind = 'transfer_in' group by expires_on) x
        """, Ct, employment, type);

    [Fact]
    public async Task G7_review_point_R_3819_FR_XM_32_corrections_of_attendance()
    {
        _h.Clock.ResetClearOfYearStart(40); // leave of a year that is not closed waits for its year end and would not move yet
        var (o, _, employment, user, days) = await LateWeekAsync();
        await CloseAsync(o, days[0]);

        var other = await SecondSignInAsync(o, employment);
        var own = await _h.PostAsync(other, "/api/hrm/attendance/adjustments", Correction(employment, days[0], "present"), Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.attendance.adjustment.own"), (own.Status, own.Text("title")));

        var asked = await _h.PostAsync(o.Hr, "/api/hrm/attendance/adjustments", Correction(employment, days[0], "present"), Ct);
        await NotDecidedByAsync(asked, user, other);
        await DecideAsync(o, asked);

        // A waiver may be asked for oneself and is decided by somebody else.
        var penalty = await _h.ScalarAsync<Guid>("select id from hrm.attendance_penalties where employment_id = $1 and work_date = $2", Ct, employment, days[2]);
        var waiver = await _h.PostAsync(user, $"/api/hrm/attendance/penalties/{penalty}/waiver", new { reason = "Flood on the road" }, Ct);
        Assert.True(waiver.Status == HttpStatusCode.Accepted, waiver.Body);
        await NotDecidedByAsync(waiver, user, other);
        await DecideAsync(o, waiver);
    }

    private async Task<Guid> SecondSignInAsync(Org o, Guid employment)
    {
        var (second, _) = await HireAsync(o, role: null);
        var user = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.ExecAsync("update hrm.employments set user_ref = $1, is_primary = false, person_id = (select person_id from hrm.employments where id = $3) where id = $2", Ct, user, second, employment);
        return user;
    }

    private async Task NotDecidedByAsync(Answer asked, params Guid[] users)
    {
        var task = await TaskOfAsync(asked);
        foreach (var u in users)
        {
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(u, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        }

        Assert.Equal("submitted", await _h.ScalarAsync<string>("select status from hrm.attendance_adjustments where id = $1", Ct, asked.Json.GetProperty("id").GetGuid()));
    }
}
