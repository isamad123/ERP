using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Leave;

/// <summary>
/// Slice S1.83e: what is left behind by somebody who moves to another company of the group (FR-XM-30). The leave the monthly job has not worked out yet goes along (R-2378), and the money the old company
/// set aside is released when the service goes along (R-2379). <b>Every policy, formula and number here is FICTIONAL and for tests only</b> (AS-4).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class CompanyMoveTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Other(Guid Company, (Guid OrgUnit, Guid Branch) Place);

    /// <summary>Another company of the group, where a move needs no approval either (as the rig has it for its own).</summary>
    private async Task<Other> SecondCompanyAsync(SettlementRig r)
    {
        var company = await _h.CompanyAsync(Ct);
        var held = await _h.PutAsync(r.Admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        return new Other(company, await _h.PlaceAsync(company, Ct));
    }

    private async Task<Guid> TypeAsync(SettlementRig r, Guid company, string code)
    {
        var made = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = company, code, nameI18n = new { en = "TEST " + code, ur = "ٹیسٹ " + code }, isPaid = true, counting = "working_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task LeavePolicyAsync(SettlementRig r, DateOnly from, params object[] types)
    {
        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
    }

    private async Task<Answer> AskMoveAsync(SettlementRig r, Other to, Guid employment, DateOnly date, string leave, string service = "keep") =>
        await _h.PostAsync(r.Hr, $"/api/hrm/employments/{employment}/transfer", new
        {
            toCompanyId = to.Company, effectiveDate = SettlementRig.Iso(date), assignment = new { orgUnitId = to.Place.OrgUnit, branchId = to.Place.Branch, title = "Officer" }, carryOver = new { service, leave },
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment),
        }, Ct);

    private async Task<Guid> MoveAsync(SettlementRig r, Other to, Guid employment, DateOnly date, string leave, string service = "keep")
    {
        var moved = await AskMoveAsync(r, to, employment, date, leave, service);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
        return moved.Json.GetProperty("id").GetGuid();
    }

    private async Task DispatchAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = jobs.Provider().GetRequiredService<EventDispatcher>();
        await dispatcher.DrainAsync(_h.Code, Ct);
    }

    /// <summary>The event of the move delivered a second time.</summary>
    private Task AgainAsync(Guid employment) => _h.ExecAsync("""
        insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
        select gen_random_uuid(), now(), event_type, aggregate_type, aggregate_id, payload, headers from hrm.outbox_messages where event_type = 'hrm.employee_separated' and aggregate_id = $1
        """, Ct, employment);

    private async Task JobAsync(string job, object? parameters = null, Guid? company = null)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await jobs.QueueAsync(job, parameters, company: company, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
    }

    private Task<string> KindsAsync(Guid employment, Guid type) => _h.ScalarAsync<string>(
        "select coalesce(string_agg(kind || ':' || q, ',' order by kind), '') from (select kind, trim_scale(sum(quantity)) q from hrm.leave_ledger where employment_id = $1 and leave_type_id = $2 group by kind) k", Ct, employment, type);

    /// <summary>R-2378 (D7 of the year simulation): the job that works out the last month runs after the move takes effect; whatever it would add is worked out by the move itself.</summary>
    [Theory]
    [InlineData("carry", "transfer_out")]
    [InlineData("encash", "encashment")]
    [InlineData("lapse", "lapse")]
    public async Task FR_XM_30_FR_HRM_LVE_02_S183e_a_move_works_out_the_leave_due_up_to_the_last_day_first_so_nothing_stays_behind(string choice, string kind)
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var there = await SecondCompanyAsync(r);
        var january = new DateOnly(r.LastMonth.Year, 1, 1);
        var (annual, casual) = (SettlementRig.Code("TA"), SettlementRig.Code("TC"));
        var (yearly, monthly) = (await TypeAsync(r, r.Company, annual), await TypeAsync(r, r.Company, casual));
        var yearlyThere = await TypeAsync(r, there.Company, annual); // the monthly type has no match there: HR maps it
        await LeavePolicyAsync(r, january, new { leaveType = annual, entitlement = new { model = "fixed_yearly", quantity = 24, proRata = "months_started" } }, new { leaveType = casual, entitlement = new { model = "monthly_accrual", quantity = 1, proRata = "none" } });
        var (e, _) = await r.HireAsync(january, 60_000m);
        var months = r.LastMonth.Month; // the months worked in the old company this leave year: 2 days of the yearly leave and 1 of the monthly for each (TEST ONLY)

        // The person is in the new company since the first of this month and no job has run: every day is still to be worked out.
        var next = await MoveAsync(r, there, e, r.LastMonth.AddMonths(1), choice);
        await DispatchAsync();
        async Task<decimal> SumAsync(Guid employment, Guid type) => await _h.ScalarAsync<decimal>("select coalesce(sum(quantity), 0) from hrm.leave_ledger where employment_id = $1 and leave_type_id = $2", Ct, employment, type);
        Assert.Contains($"{kind}:-{2 * months}", await KindsAsync(e, yearly), StringComparison.Ordinal);
        Assert.Equal(0m, await SumAsync(e, yearly));
        Assert.Equal(choice == "carry" ? $"transfer_in:{2 * months}" : string.Empty, await KindsAsync(next, yearlyThere));
        if (choice == "carry")
        {
            Assert.Equal((decimal)months, await SumAsync(e, monthly)); // waits for HR, with the last month's day in it
            var mapped = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/leave-transfer", new { maps = new[] { new { fromLeaveTypeId = monthly, toLeaveTypeId = yearlyThere } } }, Ct);
            Assert.True(mapped.Status == HttpStatusCode.OK, mapped.Body);
            Assert.Equal($"transfer_in:{3 * months}", await KindsAsync(next, yearlyThere));
        }

        Assert.Equal(0m, await SumAsync(e, monthly));

        // The nightly job and the same event again find nothing more to do for the old employment.
        var rows = await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where employment_id in ($1, $2)", Ct, e, next);
        await JobAsync("hrm.leave_accrual", new { employment_id = e });
        await AgainAsync(e);
        await DispatchAsync();
        Assert.Equal(rows, await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where employment_id in ($1, $2)", Ct, e, next));
    }

    /// <summary>
    /// R-2379 as amended (D8 of the year simulation): the new company owes the gratuity when the service went along and the leave when the leave did, so the old one closes what it set aside for each, once, and
    /// tells Finance. Without the service the gratuity stays (R-2552); leave that still waits for HR's mapping keeps its amount until it has moved.
    /// </summary>
    [Fact]
    public async Task FR_XM_30_FR_HRM_CMP_07_FR_HRM_LVE_13_S183e_a_move_with_the_service_releases_what_the_old_company_set_aside_once_and_only_when_nothing_is_owed_there()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();
        var there = await SecondCompanyAsync(r);
        var (matched, unmatched) = (SettlementRig.Code("TM"), SettlementRig.Code("TU"));
        var (type, waits) = (await TypeAsync(r, r.Company, matched), await TypeAsync(r, r.Company, unmatched));
        var typeThere = await TypeAsync(r, there.Company, matched);
        await LeavePolicyAsync(r, r.Today.AddYears(-10), new { leaveType = matched, entitlement = new { model = "manual" }, encashment = new { cap = 10 } }, new { leaveType = unmatched, entitlement = new { model = "manual" }, encashment = new { cap = 10 } });
        var before = r.LastMonth.AddMonths(-1);
        var people = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            people.Add((await r.HireAsync(before.AddYears(-3), 60_000m)).Employment);
        }

        var (kept, mapped, restarted, stays) = (people[0], people[1], people[2], people[3]);
        foreach (var (person, leaveType) in new[] { (kept, type), (mapped, waits), (restarted, type), (stays, type) })
        {
            var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{person}/leave-ledger", new { leaveTypeId = leaveType, kind = "opening", quantity = 13m, entryDate = SettlementRig.Iso(before), reason = "TEST taken over" }, Ct);
            Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
        }

        // Set aside for the month before last (TEST ONLY, by hand): 3 x 60,000 = 180,000 of gratuity and 10 of the 13 days x 60,000 / 30 = 20,000 of leave each.
        var currency = (await _h.ScalarAsync<string>("select currency_code from hrm.pay_groups where id = $1", Ct, r.O.PayGroup)).Trim();
        var (gratuity, leave) = ($"180000:180000:{currency}", $"20000:20000:{currency}");
        var (gratuityClosed, leaveClosed) = ($"{gratuity},-180000:0:{currency}", $"{leave},-20000:0:{currency}");
        var earlier = await r.RegularMonthAsync(before);
        await r.AccrueAsync(earlier);
        async Task<(string Gratuity, string Leave)> AsideAsync(Guid person) => (await r.LiabilityAsync(person, "gratuity"), await r.LiabilityAsync(person, "leave_encashment"));
        foreach (var person in people)
        {
            Assert.Equal((gratuity, leave), await AsideAsync(person));
        }

        // Three are in the new company from the first of this month on.
        var first = r.LastMonth.AddMonths(1);
        await MoveAsync(r, there, kept, first, "carry");
        await MoveAsync(r, there, mapped, first, "carry");
        await MoveAsync(r, there, restarted, first, "carry", service: "restart");
        await DispatchAsync();
        Assert.Equal((gratuityClosed, leaveClosed), await AsideAsync(kept));
        Assert.Equal((gratuityClosed, leave), await AsideAsync(mapped)); // 13 days wait for HR: they are still owed here
        Assert.Equal((gratuity, leaveClosed), await AsideAsync(restarted)); // the service stays, the leave went along
        Assert.Equal((gratuity, leave), await AsideAsync(stays));

        // Finance hears of it like of any accrual, in the period of the last day: the kind and the movement, never a person.
        var own = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, r.LastMonth);
        async Task<string> ToldAsync() => await _h.ScalarAsync<string>("""
            select coalesce(string_agg((k->>'kind') || ':' || (k->>'movement')::numeric(19,0) || ':' || (o.payload->>'currencyCode'), ',' order by k->>'kind'), '')
            from hrm.outbox_messages o, jsonb_array_elements(o.payload->'byKind') k where o.event_type = 'hrm.liability.accrued' and o.aggregate_id = $1 and (k->>'movement')::numeric < 0
            """, Ct, own);
        Assert.Equal($"gratuity:-180000:{currency},gratuity:-180000:{currency},leave_encashment:-20000:{currency},leave_encashment:-20000:{currency}", await ToldAsync());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.liability.accrued' and (payload::text like '%' || $1 || '%' or payload::text like '%' || $2 || '%')", Ct, kept.ToString(), mapped.ToString()));

        // HR says which type the waiting days go to: with the last day gone, the rest is released too.
        var map = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{mapped}/leave-transfer", new { maps = new[] { new { fromLeaveTypeId = waits, toLeaveTypeId = typeThere } } }, Ct);
        Assert.True(map.Status == HttpStatusCode.OK, map.Body);
        Assert.Equal((gratuityClosed, leaveClosed), await AsideAsync(mapped));

        // The same event again writes nothing more, and neither does the nightly accrual, which still does the whole last month for the one who stays: a release is no accrual of its month.
        var taken = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{stays}/leave-ledger", new { leaveTypeId = type, kind = "adjustment", quantity = -8m, entryDate = SettlementRig.Iso(r.LastMonth), reason = "TEST correction" }, Ct);
        Assert.True(taken.Status == HttpStatusCode.Created, taken.Body); // 5 days left: 10,000
        await AgainAsync(kept);
        await DispatchAsync();
        Assert.Equal(own, await r.RegularMonthAsync(r.LastMonth));
        await JobAsync("hrm.liability_accrue");
        await r.AccrueAsync(earlier);
        Assert.Equal((gratuityClosed, leaveClosed), await AsideAsync(kept));
        Assert.Equal((gratuityClosed, leaveClosed), await AsideAsync(mapped));
        Assert.Equal((gratuity, leaveClosed), await AsideAsync(restarted)); // the service stays, the leave went along
        Assert.Equal(($"{gratuity},0:180000:{currency}", $"{leave},-10000:10000:{currency}"), await AsideAsync(stays));
        Assert.Equal(["gratuity:-180000", "gratuity:-180000", "leave_encashment:-10000", "leave_encashment:-20000", "leave_encashment:-20000", "leave_encashment:-20000"], (await ToldAsync()).Split(',').Select(t => t[..t.LastIndexOf(':')]).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A move recorded late. While last month's payroll is final it is refused; once that payroll is opened again it goes through, and the money the old company has set aside for the month already is closed
    /// in that month, with no month before it changed.
    /// </summary>
    [Fact]
    public async Task FR_XM_30_FR_HRM_CMP_07_S183e_a_move_recorded_late_closes_the_balance_in_the_newest_month_and_no_earlier_one_changes()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.GratuityPolicyAsync();
        var there = await SecondCompanyAsync(r);
        var before = r.LastMonth.AddMonths(-1);
        var (e, _) = await r.HireAsync(before.AddYears(-3), 60_000m);
        await r.AccrueAsync(await r.RegularMonthAsync(before));
        var newest = await r.RegularMonthAsync(r.LastMonth);
        await r.AccrueAsync(newest);
        var rows = await r.LiabilityAsync(e, "gratuity"); // three whole years at 60,000 since the month before last (TEST ONLY)
        Assert.StartsWith("180000:180000:", rows, StringComparison.Ordinal);

        var refused = await AskMoveAsync(r, there, e, r.LastMonth, "carry");
        Assert.Contains("errors.hrm.employment.termination_in_locked_period", refused.Body, StringComparison.Ordinal);
        await _h.ExecAsync("""
            update hrm.pay_runs set status = 'calculated', reopened_reason = 'TEST by hand', workflow_instance_id = null,
                stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'reopened', 'reason', 'TEST by hand', 'at', now(), 'by', created_by)) where pay_period_id = $1
            """, Ct, newest);
        await MoveAsync(r, there, e, r.LastMonth, "carry"); // in the new company since the first of last month
        await DispatchAsync();
        var currency = rows[(rows.LastIndexOf(':') + 1)..];
        Assert.Equal($"{rows},0:180000:{currency},-180000:0:{currency}", await r.LiabilityAsync(e, "gratuity")); // the month's own row is taken back, then the balance is closed
        Assert.Equal(newest, await _h.ScalarAsync<Guid>("select pay_period_id from hrm.liability_accruals where employment_id = $1 and movement < 0", Ct, e));
    }
}
