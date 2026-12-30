using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;

namespace Erp.IntegrationTests.PaySetup;

/// <summary>Pay months made by mistake are taken away again (G7, B38, R-3763; FR-HRM-PAY-01, -38), and the next pay year is not forgotten (R-3769).</summary>
public sealed partial class PayCalendarTests
{
    private Task<string> UsesAsync(Guid user, Guid group, int year) => RemoveAsync(user, group, year, HttpStatusCode.Conflict);

    /// <summary>The refusal as "title:words", or "done:count".</summary>
    private async Task<string> RemoveAsync(Guid user, Guid group, int year, HttpStatusCode expected)
    {
        var answer = await _h.PostAsync(user, $"{Groups}/{group}/periods/remove", new { taxYear = year }, Ct);
        Assert.True(answer.Status == expected, answer.Body);
        return expected == HttpStatusCode.OK ? "done:" + answer.Json.GetProperty("count").GetInt32()
            : answer.Text("title") + ":" + (answer.Json.TryGetProperty("uses", out var uses) ? string.Join(',', uses.EnumerateArray().Select(x => x.GetString())) : "");
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_01_FR_HRM_PAY_38_the_months_of_a_year_nobody_used_are_taken_away_and_the_rhythm_can_then_be_changed()
    {
        var admin = await PayAdminAsync();
        var (company, place) = await CompanyAsync();
        var (group, _, version) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28);
        var year = Today.Year + 1;
        Assert.Equal("errors.hrm.pay.periods_none:", await UsesAsync(admin, group, year));
        var periods = await GenerateAsync(admin, group, year);
        var second = periods[1].GetProperty("id").GetGuid();

        // Looking at the attendance of a month opens its attendance side; that is no use of it.
        await _h.ExecAsync("""
            insert into hrm.attendance_periods (id, company_id, pay_group_id, pay_period_id, period_start, period_end, status, created_at, created_by, updated_at, updated_by, row_version)
            select gen_random_uuid(), company_id, pay_group_id, id, start_date, end_date, 'open', now(), created_by, now(), created_by, 1 from hrm.pay_periods where id = $1
            """, Ct, second);

        // An amount entered for one of the months: named in the refusal, and nothing is gone.
        var employment = await HireAsync(await _h.UserAsync(Ct, null, "hr_admin"), company, place, group);
        var run = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by)
            select $1, company_id, $2, pay_group_id, id, 'regular', 'PKR', '[]'::jsonb, 'created', now(), created_by, now(), created_by from hrm.pay_periods where id = $3
            """, Ct, run, "PR-" + Guid.NewGuid().ToString("N")[..10], second);
        Assert.Equal("errors.hrm.pay.periods_used:runs", await UsesAsync(admin, group, year));
        Web.WebAnswers.Same("periods-in-use", (await _h.PostAsync(admin, $"{Groups}/{group}/periods/remove", new { taxYear = year }, Ct)).Json, "title", "uses");
        Assert.Equal(12L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_periods where pay_group_id = $1", Ct, group));
        await _h.ExecAsync("delete from hrm.pay_runs where id = $1", Ct, run);

        // A month that is open is in use, whatever else names it.
        await _h.ExecAsync("update hrm.pay_periods set status = 'open' where id = $1", Ct, periods[0].GetProperty("id").GetGuid());
        Assert.StartsWith("errors.hrm.pay.periods_opened", await UsesAsync(admin, group, year), StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.pay_periods set status = 'future' where id = $1", Ct, periods[0].GetProperty("id").GetGuid());

        // Who may not make the months may not take them away; then they go, the group's rhythm is free again and the year is made anew.
        var reader = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Groups}/{group}/periods/remove", new { taxYear = year }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PutAsync(admin, $"{Groups}/{group}", new { frequency = "weekly", rowVersion = version }, Ct)).Status);
        Assert.Equal("done:12", await RemoveAsync(admin, group, year, HttpStatusCode.OK));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.attendance_periods where pay_group_id = $1", Ct, group));
        version = await _h.ScalarAsync<long>("select row_version from hrm.pay_groups where id = $1", Ct, group);
        var changed = await _h.PutAsync(admin, $"{Groups}/{group}", new { frequency = "weekly", cutOffDay = 1, paymentDay = 2, rowVersion = version }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.True((await GenerateAsync(admin, group, year, "monday")).Length >= 52);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.pay_periods' and action = 'delete' and entity_id = $1", Ct, second) == 1);
        Assert.NotEqual(Guid.Empty, employment);
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_38_payroll_is_told_in_time_that_the_months_run_out_and_once_more_when_the_last_one_has_ended()
    {
        var admin = await PayAdminAsync();
        var (company, place) = await CompanyAsync();
        var (group, code, _) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28);
        await GenerateAsync(admin, group, Today.Year);
        await HireAsync(await _h.UserAsync(Ct, null, "hr_admin"), company, place, group);
        var (idle, _, _) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28); // nobody is paid with it: nobody needs its months
        await GenerateAsync(admin, idle, Today.Year);
        var last = new DateOnly(Today.Year, 12, 31);
        try
        {
            await RemindAsync(last.AddDays(-31));
            Assert.Equal("", await ToldAsync(group));
            await RemindAsync(last.AddDays(-30)); // the setting's 30 days
            await RemindAsync(last.AddDays(-29));
            Assert.Equal($"{code}:{Iso(last)}:false", await ToldAsync(group));
            await RemindAsync(last.AddDays(1));
            await RemindAsync(last.AddDays(2));
            Assert.Equal($"{code}:{Iso(last)}:false|{code}:{Iso(last)}:true", await ToldAsync(group));
            Assert.Equal("", await ToldAsync(idle));

            // Made: nobody is reminded any more.
            await GenerateAsync(admin, group, last.Year + 1);
            await RemindAsync(last.AddDays(20));
            Assert.Equal(2, (await ToldAsync(group)).Split('|').Length);
        }
        finally
        {
            _h.Clock.Reset();
        }
    }

    private Task<string> ToldAsync(Guid group) => _h.ScalarAsync<string>("""
        select coalesce(string_agg(payload->>'pay_group_code' || ':' || (payload->>'last_date') || ':' || (payload->>'ended'), '|' order by occurred_at), '')
        from hrm.outbox_messages where event_type = 'hrm.pay.periods_missing' and aggregate_id = $1
        """, Ct, group);

    private async Task RemindAsync(DateOnly day)
    {
        _h.Clock.Advance(new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.QueueAsync("hrm.pay_cutoff_reminders", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
    }

    [Fact]
    public async Task G7_FR_HRM_ATT_10_FR_HRM_PAY_38_attendance_days_that_waited_for_their_month_are_worked_out_when_the_months_are_made()
    {
        var admin = await PayAdminAsync();
        var (company, place) = await CompanyAsync();
        var (group, _, _) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var employment = await HireAsync(hr, company, place, group, daysAgo: 20);
        await GenerateAsync(admin, group, Today.Year + 1); // a year still to come: nothing of it lies in the past, so nothing is queued
        Assert.Equal(0L, await QueuedAsync(group));
        var made = Assert.Single((await GenerateBeforeAsync(admin, group)).Take(1));
        Assert.Equal(JsonValueKind.Object, made.ValueKind);
        Assert.True(await QueuedAsync(group) >= 1);
        Assert.Equal(Iso(Today.AddDays(-1)), await _h.ScalarAsync<string>("select max(r.parameters->>'to') from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.attendance_process' and r.parameters->>'pay_group_id' = $1", Ct, group.ToString()));

        // The runs do their work: the days of the group's people are looked at (without an attendance policy a day has no result, and the run says so instead of failing).
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.attendance_process' and r.parameters->>'pay_group_id' = $1 and r.status <> 'succeeded'", Ct, group.ToString()));
        Assert.NotEqual(Guid.Empty, employment);

        // The first periods of a new pay group nobody is in yet: there is nothing to work out.
        var (nobody, _, _) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28);
        await GenerateAsync(admin, nobody, Today.Year);
        Assert.Equal(0L, await QueuedAsync(nobody));
    }

    private Task<long> QueuedAsync(Guid group) =>
        _h.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.attendance_process' and r.parameters->>'pay_group_id' = $1", Ct, group.ToString());

    /// <summary>The current year, made although the next one exists already.</summary>
    private async Task<JsonElement[]> GenerateBeforeAsync(Guid admin, Guid group) => await GenerateAsync(admin, group, Today.Year);

    /// <summary>R-3826: a loan change names the months it moves between; what the list does not know is still said, as something else, never as nothing.</summary>
    [Fact]
    public async Task G7_R_3826_FR_HRM_PAY_38_a_loan_change_and_anything_else_that_names_a_month_are_said_when_the_year_is_to_be_taken_away()
    {
        var admin = await PayAdminAsync();
        var (company, _) = await CompanyAsync();
        var (group, _, _) = await GroupAsync(admin, company, startMonth: 1, cutOff: 25, payment: 28);
        var year = Today.Year + 1;
        var month = (await GenerateAsync(admin, group, year))[1].GetProperty("id").GetGuid();
        await _h.RowAsync("hrm.loan_adjustments", company, new Dictionary<string, object?> { ["action"] = "hold", ["from_period_id"] = month, ["to_period_id"] = null }, Ct);
        Assert.Equal("errors.hrm.pay.periods_used:loan_changes", await UsesAsync(admin, group, year));

        // Something the list has no word for, in another year (the row above is append-only).
        month = (await GenerateAsync(admin, group, year + 1))[1].GetProperty("id").GetGuid();
        await _h.RowAsync("hrm.liability_accruals", company, new Dictionary<string, object?> { ["pay_period_id"] = month }, Ct);
        Assert.Equal("errors.hrm.pay.periods_used:other", await UsesAsync(admin, group, year + 1));
        Assert.Equal(24L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_periods where pay_group_id = $1", Ct, group));
    }

    /// <summary>R-3821: an amount entered while the year is being taken away is refused in words; nothing is kept without its month.</summary>
    [Fact]
    public async Task G7_R_3821_FR_HRM_PAY_38_an_amount_for_a_month_that_is_taken_away_at_that_moment_is_refused_in_words()
    {
        var rig = await PayRuns.PayRunRig.CreateAsync(_h, fx);
        var component = await rig.ComponentAsync("earning", 1, PayRuns.PayRunRig.Version(rig.Period.Start.AddDays(-400), "manual"), oneTime: true);
        var employment = await rig.HireAsync(rig.Period.Start.AddDays(-30));
        var month = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 order by start_date desc limit 1", Ct, rig.Group);
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, "delete from hrm.pay_periods where id = $1", Ct, month);
        var entering = _h.PostAsync(rig.Manager, "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = employment, payPeriodId = month, componentId = component.Id, amount = 500m } } }, Ct);
        await _h.UntilBlockedByAsync(c, entering, Ct);
        await tx.CommitAsync(Ct);
        var answer = await entering;
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.pay.input.period_gone"), (answer.Status, answer.Text("title")));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where employment_id = $1", Ct, employment));
    }
}
