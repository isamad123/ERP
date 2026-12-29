using System.Net;
using Erp.IntegrationTests.Settlements;

namespace Erp.IntegrationTests.Leave;

/// <summary>What a move cannot settle on its first day, and what it never settles by itself (review of S1.83e, R-2550 to R-2554). Every rule and number is FICTIONAL and for tests only (AS-4).</summary>
public sealed partial class CompanyMoveTests
{
    /// <summary>The status and balance of each leave type in HR's list of the transfer, in the order of the codes.</summary>
    private async Task<string> ItemsAsync(SettlementRig r, Guid employment)
    {
        var view = await _h.GetAsync(r.Hr, $"/api/hrm/employments/{employment}/leave-transfer", Ct);
        Assert.True(view.Status == HttpStatusCode.OK, view.Body);
        return string.Join(',', view.Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("code").GetString()![..2] + ":" + i.GetProperty("status").GetString() + ":" + i.GetProperty("balance").GetDecimal().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)));
    }

    private async Task MapAsync(SettlementRig r, Guid employment, Guid from, Guid to)
    {
        var mapped = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{employment}/leave-transfer", new { maps = new[] { new { fromLeaveTypeId = from, toLeaveTypeId = to } } }, Ct);
        Assert.True(mapped.Status == HttpStatusCode.OK, mapped.Body);
    }

    private async Task EntryAsync(SettlementRig r, Guid employment, Guid type, string kind, decimal quantity, DateOnly on)
    {
        var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{employment}/leave-ledger", new { leaveTypeId = type, kind, quantity, entryDate = SettlementRig.Iso(on), reason = "TEST" }, Ct);
        Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
    }

    private Task<string> PeriodOfReleaseAsync(Guid employment, string kind) => _h.ScalarAsync<string>(
        "select coalesce(string_agg(p.start_date::text, ','), '') from hrm.liability_accruals a join hrm.pay_periods p on p.id = a.pay_period_id where a.employment_id = $1 and a.kind = $2 and a.movement < 0", Ct, employment, kind);

    /// <summary>
    /// R-2550: leave earned by the days worked is known only when the last month's attendance is locked, after the move. What is there goes at once, the type waits, and when the old company's payroll is
    /// final the rest goes the same way: also into the type HR chose, also as a payout; nothing goes twice. Until then the money for the leave stays.
    /// </summary>
    [Fact]
    public async Task FR_XM_30_FR_HRM_LVE_02_FR_HRM_LVE_13_S183e_leave_earned_by_days_worked_waits_for_the_last_payroll_and_then_goes_along_too()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();
        var there = await SecondCompanyAsync(r);
        var (matched, unmatched) = (SettlementRig.Code("WA"), SettlementRig.Code("WB"));
        var (a, b) = (await TypeAsync(r, r.Company, matched), await TypeAsync(r, r.Company, unmatched));
        var aThere = await TypeAsync(r, there.Company, matched);
        await LeavePolicyAsync(r, r.Today.AddYears(-10),
            new { leaveType = matched, entitlement = new { model = "per_days_worked", quantity = 0.5, per = 1 }, encashment = new { cap = 30 } },
            new { leaveType = unmatched, entitlement = new { model = "manual" }, encashment = new { cap = 30 } });
        var before = r.LastMonth.AddMonths(-1);
        var (none, some, paid) = ((await r.HireAsync(before.AddYears(-3), 60_000m)).Employment, (await r.HireAsync(before.AddYears(-3), 60_000m)).Employment, (await r.HireAsync(before.AddYears(-3), 60_000m)).Employment);
        await EntryAsync(r, some, a, "opening", 5m, before);
        await EntryAsync(r, paid, a, "opening", 5m, before);
        await EntryAsync(r, none, b, "opening", 3m, before);
        await r.AccrueAsync(await r.RegularMonthAsync(before)); // set aside (TEST ONLY): 60,000 / 30 for each day of leave
        var currency = (await _h.ScalarAsync<string>("select currency_code from hrm.pay_groups where id = $1", Ct, r.O.PayGroup)).Trim();

        // Twenty days worked in the last month (TEST ONLY): ten days of leave each, known once the month is locked.
        var own = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, r.LastMonth);
        var month = (Guid)(await _h.RowAsync("hrm.attendance_periods", r.Company, new Dictionary<string, object?>
        {
            ["pay_group_id"] = r.O.PayGroup, ["pay_period_id"] = own, ["period_start"] = r.LastMonth, ["period_end"] = r.LastMonth.AddMonths(1).AddDays(-1), ["status"] = "open",
        }, Ct))["id"]!;
        foreach (var person in new[] { none, some, paid })
        {
            for (var day = 0; day < 20; day++)
            {
                await _h.RowAsync("hrm.attendance_days", r.Company, new Dictionary<string, object?>
                {
                    ["employment_id"] = person, ["work_date"] = r.LastMonth.AddDays(day), ["result"] = "present", ["day_type"] = "working", ["worked_minutes"] = 480, ["period_id"] = month,
                }, Ct);
            }
        }

        var first = r.LastMonth.AddMonths(1);
        var (noneThere, someThere) = (await MoveAsync(r, there, none, first, "carry"), await MoveAsync(r, there, some, first, "carry"));
        await MoveAsync(r, there, paid, first, "encash");
        await DispatchAsync();
        await AgainAsync(some);
        await DispatchAsync();
        Assert.Equal("transfer_in:5", await KindsAsync(someThere, aThere)); // what is there goes at once
        Assert.Equal("opening:5,transfer_out:-5", await KindsAsync(some, a));
        Assert.Equal("encashment:-5,opening:5", await KindsAsync(paid, a));
        Assert.Equal("WA:waiting_payroll:0,WB:needs_mapping:3", await ItemsAsync(r, none));
        Assert.Equal("WA:waiting_payroll:5", await ItemsAsync(r, some));
        Assert.Equal("WA:waiting_payroll:5", await ItemsAsync(r, paid));
        Assert.Equal($"10000:10000:{currency}", await r.LiabilityAsync(some, "leave_encashment")); // days are still to come here
        Assert.EndsWith($",-180000:0:{currency}", await r.LiabilityAsync(some, "gratuity"), StringComparison.Ordinal); // the gratuity does not wait

        // The last payroll is worked out and the monthly job runs before it is final: nothing is final, nothing is released.
        var run = await _h.PostAsync(r.Hr, "/api/hrm/pay-runs", new { payGroupId = r.O.PayGroup, payPeriodId = own }, Ct);
        Assert.True(run.Status == HttpStatusCode.Created, run.Body);
        await r.CalculateRunAsync(run.Json.GetProperty("id").GetGuid());
        await JobAsync("hrm.leave_accrual", new { employment_id = some });
        Assert.Equal("WA:waiting_payroll:15", await ItemsAsync(r, some));
        Assert.Equal($"10000:10000:{currency}", await r.LiabilityAsync(some, "leave_encashment"));

        var locked = await r.LockRunAsync(run.Json.GetProperty("id").GetGuid());
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        await DispatchAsync();
        Assert.Equal("transfer_in:15", await KindsAsync(someThere, aThere));
        Assert.Equal("accrual:10,opening:5,transfer_out:-15", await KindsAsync(some, a));
        Assert.Equal("accrual:10,encashment:-15,opening:5", await KindsAsync(paid, a));
        Assert.Equal("transfer_in:10", await KindsAsync(noneThere, aThere));
        Assert.Equal("WA:posted:15", await ItemsAsync(r, some));
        Assert.Equal("WA:posted:10,WB:needs_mapping:3", await ItemsAsync(r, none));
        Assert.Equal($"10000:10000:{currency},-10000:0:{currency}", await r.LiabilityAsync(some, "leave_encashment"));
        Assert.Equal($"6000:6000:{currency}", await r.LiabilityAsync(none, "leave_encashment")); // three days wait for HR
        await MapAsync(r, none, b, aThere);
        Assert.Equal("transfer_in:13", await KindsAsync(noneThere, aThere));
        Assert.Equal($"6000:6000:{currency},-6000:0:{currency}", await r.LiabilityAsync(none, "leave_encashment"));

        // Every pair names one source, and nothing asks for more a second time.
        Assert.Equal(0L, await _h.ScalarAsync<long>("""
            select count(*) from hrm.leave_ledger o where o.employment_id in ($1, $2) and o.kind = 'transfer_out'
              and (select count(*) from hrm.leave_ledger i where i.kind = 'transfer_in' and i.source_id = o.source_id and i.quantity = -o.quantity) <> 1
            """, Ct, none, some));
        var rows = await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where company_id in ($1, $2)", Ct, r.Company, there.Company);
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            select gen_random_uuid(), now(), event_type, aggregate_type, aggregate_id, payload, headers from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and payload ->> 'pay_run_id' = $1
            """, Ct, run.Json.GetProperty("id").GetGuid().ToString());
        await AgainAsync(some);
        await AgainAsync(paid);
        await DispatchAsync();
        await JobAsync("hrm.leave_accrual", company: r.Company);
        Assert.Equal(rows, await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where company_id in ($1, $2)", Ct, r.Company, there.Company));
    }

    /// <summary>R-2555: all the leave expires, part of it went along, and then HR takes a used day back. That day of the same lot follows with its own expiry, and the list has nothing left to do.</summary>
    [Fact]
    public async Task FR_XM_30_FR_HRM_LVE_03_S183f_a_used_day_taken_back_after_the_move_follows_with_its_own_expiry()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var there = await SecondCompanyAsync(r);
        var code = SettlementRig.Code("WE");
        var (type, typeThere) = (await TypeAsync(r, r.Company, code), await TypeAsync(r, there.Company, code));
        await LeavePolicyAsync(r, r.Today.AddYears(-10), new { leaveType = code, entitlement = new { model = "per_days_worked", quantity = 0.5, per = 1 } });
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-3), 60_000m);
        var expires = r.LastMonth.AddMonths(4);
        var opening = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/leave-ledger", new { leaveTypeId = type, kind = "opening", quantity = 3m, entryDate = SettlementRig.Iso(r.LastMonth), expiresOn = SettlementRig.Iso(expires), reason = "TEST" }, Ct);
        Assert.True(opening.Status == HttpStatusCode.Created, opening.Body);
        await EntryAsync(r, e, type, "adjustment", -1m, r.LastMonth.AddDays(4));
        var next = await MoveAsync(r, there, e, r.LastMonth.AddMonths(1), "carry");
        await DispatchAsync();
        Assert.Equal("transfer_in:2", await KindsAsync(next, typeThere));

        var used = await _h.ScalarAsync<Guid>("select id from hrm.leave_ledger where employment_id = $1 and quantity = -1", Ct, e);
        var back = await _h.PostAsync(r.Hr, $"/api/hrm/leave-ledger/{used}/reverse", new { reason = "TEST not taken" }, Ct);
        Assert.True(back.Status is HttpStatusCode.OK or HttpStatusCode.Created, back.Body);
        await JobAsync("hrm.leave_accrual", new { employment_id = e });
        await JobAsync("hrm.leave_accrual", new { employment_id = e });
        Assert.Equal("transfer_in:3", await KindsAsync(next, typeThere));
        Assert.Equal((2L, 2L), (await _h.ScalarAsync<long>("select count(*) from hrm.leave_ledger where employment_id = $1 and expires_on = $2", Ct, next, expires), await _h.ScalarAsync<long>("select count(distinct source_id) from hrm.leave_ledger where employment_id = $1", Ct, next)));
        Assert.Equal("WE:waiting_payroll:3", await ItemsAsync(r, e));
    }

    /// <summary>R-2551: HR says late what becomes of some leave, or a last period closes without a payroll. A closed month takes nothing: the first one that is not closed does, and without one the balance waits for it.</summary>
    [Fact]
    public async Task FR_XM_30_FR_XM_05_FR_HRM_LVE_13_S183e_a_late_mapping_never_writes_into_a_closed_month()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        await r.SettlementPolicyAsync();
        var there = await SecondCompanyAsync(r);
        var type = await TypeAsync(r, r.Company, SettlementRig.Code("TU"));
        var target = await TypeAsync(r, there.Company, SettlementRig.Code("TV"));
        var code = await _h.ScalarAsync<string>("select code from hrm.leave_types where id = $1", Ct, type);
        await LeavePolicyAsync(r, r.Today.AddYears(-10), new { leaveType = code, entitlement = new { model = "manual" }, encashment = new { cap = 30 } });
        var before = r.LastMonth.AddMonths(-1);
        var (next, later) = ((await r.HireAsync(before.AddYears(-3), 60_000m)).Employment, (await r.HireAsync(before.AddYears(-3), 60_000m)).Employment);
        foreach (var e in new[] { next, later })
        {
            await EntryAsync(r, e, type, "opening", 10m, before);
        }

        await r.AccrueAsync(await r.RegularMonthAsync(before));
        foreach (var e in new[] { next, later })
        {
            await MoveAsync(r, there, e, r.LastMonth.AddMonths(1), "carry");
        }

        await DispatchAsync();
        await r.RegularMonthAsync(r.LastMonth);
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where pay_group_id = $1 and start_date <= $2", Ct, r.O.PayGroup, r.LastMonth);
        await MapAsync(r, next, type, target);
        Assert.Equal(SettlementRig.Iso(r.LastMonth.AddMonths(1)), await PeriodOfReleaseAsync(next, "leave_encashment"));

        // No period is open at all: the leave goes along, the money waits, and the monthly job closes it once there is one.
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where pay_group_id = $1 and status <> 'closed'", Ct, r.O.PayGroup);
        await MapAsync(r, later, type, target);
        Assert.Equal("opening:10,transfer_out:-10", await KindsAsync(later, type));
        Assert.Equal(string.Empty, await PeriodOfReleaseAsync(later, "leave_encashment"));
        var extended = (await _h.ScalarAsync<DateOnly>("select max(end_date) from hrm.pay_periods where pay_group_id = $1", Ct, r.O.PayGroup)).AddDays(1);
        await _h.RowAsync("hrm.pay_periods", r.Company, new Dictionary<string, object?>
        {
            ["pay_group_id"] = r.O.PayGroup, ["tax_year"] = extended.Year + 50, ["period_no"] = 1, ["start_date"] = extended, ["end_date"] = extended.AddMonths(1).AddDays(-1), ["cut_off_date"] = extended, ["payment_date"] = extended.AddMonths(1).AddDays(-1), ["status"] = "future",
        }, Ct); // the calendar is extended
        await JobAsync("hrm.leave_accrual", new { employment_id = later });
        await JobAsync("hrm.leave_accrual", new { employment_id = later });
        Assert.Equal(SettlementRig.Iso(extended), await PeriodOfReleaseAsync(later, "leave_encashment"));
    }

    /// <summary>R-2553: the move is entered late, and the old company has leave of days after the last one. It stays there; HR hears of it once, with the days, and finds each on the list of the transfer.</summary>
    [Fact]
    public async Task FR_XM_30_S183e_HR_is_told_which_days_after_the_last_one_stay_in_the_old_company_and_nothing_is_corrected()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.LeaveYearFromAsync(r.LastMonth.AddMonths(-1)); // both months of the case lie in one leave year (R-3220)
        var there = await SecondCompanyAsync(r);
        var code = SettlementRig.Code("TL");
        var (type, typeThere) = (await TypeAsync(r, r.Company, code), await TypeAsync(r, there.Company, code));
        await LeavePolicyAsync(r, r.Today.AddYears(-10), new { leaveType = code, entitlement = new { model = "manual" } });
        var (late, clean) = ((await r.HireAsync(r.LastMonth.AddYears(-3), 60_000m)).Employment, (await r.HireAsync(r.LastMonth.AddYears(-3), 60_000m)).Employment);
        foreach (var e in new[] { late, clean })
        {
            await EntryAsync(r, e, type, "opening", 10m, r.LastMonth.AddMonths(-1));
        }

        var tenth = r.LastMonth.AddDays(9);
        await EntryAsync(r, late, type, "adjustment", -2m, tenth); // two days off, entered by hand
        await EntryAsync(r, late, type, "adjustment", -1m, tenth.AddDays(5));
        var undone = await _h.ScalarAsync<Guid>("select id from hrm.leave_ledger where employment_id = $1 and quantity = -1", Ct, late);
        var back = await _h.PostAsync(r.Hr, $"/api/hrm/leave-ledger/{undone}/reverse", new { reason = "TEST by mistake" }, Ct);
        Assert.True(back.Status is HttpStatusCode.OK or HttpStatusCode.Created, back.Body);
        var request = (Guid)(await _h.RowAsync("hrm.leave_requests", r.Company, new Dictionary<string, object?>
        {
            ["employment_id"] = late, ["leave_type_id"] = type, ["request_no"] = "TEST-LR-1", ["start_date"] = tenth.AddDays(7), ["end_date"] = tenth.AddDays(7), ["status"] = "approved",
        }, Ct))["id"]!;
        await _h.RowAsync("hrm.leave_request_days", r.Company, new Dictionary<string, object?>
        {
            ["leave_request_id"] = request, ["employment_id"] = late, ["leave_date"] = tenth.AddDays(7), ["quantity"] = 1m, ["request_status"] = "approved", ["day_kind"] = "leave",
        }, Ct);

        var next = await MoveAsync(r, there, late, r.LastMonth, "carry"); // entered this month, in force since the first of the last one
        await MoveAsync(r, there, clean, r.LastMonth, "carry");
        await DispatchAsync();
        await AgainAsync(late);
        await DispatchAsync();
        Assert.Equal("transfer_in:10", await KindsAsync(next, typeThere)); // the whole balance of the last day: nothing is taken off by itself

        var view = await _h.GetAsync(r.Hr, $"/api/hrm/employments/{late}/leave-transfer", Ct);
        Assert.Equal([$"{SettlementRig.Iso(tenth)}:adjustment:-2:", $"{SettlementRig.Iso(tenth.AddDays(7))}:usage:-1:TEST-LR-1"], view.Json.GetProperty("afterLastDay").EnumerateArray()
            .Select(d => $"{d.GetProperty("date").GetString()}:{d.GetProperty("kind").GetString()}:{d.GetProperty("quantity").GetDecimal():0.##}:{d.GetProperty("requestNo").GetString()}"));
        Assert.Equal(0, (await _h.GetAsync(r.Hr, $"/api/hrm/employments/{clean}/leave-transfer", Ct)).Json.GetProperty("afterLastDay").GetArrayLength());

        // One notice for the move that needs it; it names the days and where to look, and no kind of leave.
        const string Told = "select count(*) from hrm.outbox_messages where event_type = 'hrm.leave_transfer.after_last_day' and payload ->> 'employment_id' = $1";
        Assert.Equal((1L, 0L), (await _h.ScalarAsync<long>(Told, Ct, late.ToString()), await _h.ScalarAsync<long>(Told, Ct, clean.ToString())));
        var notice = await _h.ScalarAsync<string>("select payload::text from hrm.outbox_messages where event_type = 'hrm.leave_transfer.after_last_day' and payload ->> 'employment_id' = $1", Ct, late.ToString());
        Assert.Contains($"{SettlementRig.Iso(tenth)}, {SettlementRig.Iso(tenth.AddDays(7))}", notice, StringComparison.Ordinal);
        Assert.Contains($"/time/leave-admin/ledger?employment={late}", notice, StringComparison.Ordinal);
        Assert.DoesNotContain(code, notice, StringComparison.Ordinal);
    }

    /// <summary>R-2554: leave of an earlier leave year waits for that year's end. The money for the leave waits with it, and goes in the transaction that closes the year.</summary>
    [Fact]
    public async Task FR_XM_30_FR_HRM_LVE_11_FR_HRM_LVE_13_S183e_the_money_for_leave_that_waits_for_a_year_end_is_released_by_that_year_end()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var there = await SecondCompanyAsync(r);
        var code = SettlementRig.Code("TY");
        var (type, typeThere) = (await TypeAsync(r, r.Company, code), await TypeAsync(r, there.Company, code));
        await LeavePolicyAsync(r, r.Today.AddYears(-10), new { leaveType = code, entitlement = new { model = "manual" }, encashment = new { cap = 30 }, carryForward = new { cap = 30 } });
        var before = r.LastMonth.AddMonths(-1);
        var (e, _) = await r.HireAsync(before.AddYears(-3), 60_000m);
        var lastYear = r.LastMonth.Year - 1;
        await EntryAsync(r, e, type, "opening", 4m, new DateOnly(lastYear, 6, 1));
        await r.AccrueAsync(await r.RegularMonthAsync(before));
        var aside = await r.LiabilityAsync(e, "leave_encashment"); // 4 days x 60,000 / 30 (TEST ONLY)
        Assert.StartsWith("8000:8000:", aside, StringComparison.Ordinal);

        var next = await MoveAsync(r, there, e, r.LastMonth.AddMonths(1), "carry");
        await DispatchAsync();
        Assert.Equal("TY:waiting_year_end:0", await ItemsAsync(r, e));
        Assert.Equal(aside, await r.LiabilityAsync(e, "leave_encashment"));

        await JobAsync("hrm.leave_year_end", new { leave_year = lastYear }, r.Company);
        var run = await _h.ScalarAsync<Guid>("select id from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, r.Company);
        var held = await _h.PostAsync(r.Hr, $"/api/hrm/leave-year-end-runs/{run}/confirm", new { reason = "Year closed" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var second = await _h.UserAsync(Ct, null, "hr_admin");
        var approved = await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("transfer_in:4", await KindsAsync(next, typeThere));
        Assert.Equal("TY:posted:4", await ItemsAsync(r, e));
        Assert.Equal($"{aside},-8000:0:{aside[(aside.LastIndexOf(':') + 1)..]}", await r.LiabilityAsync(e, "leave_encashment"));
    }
}
