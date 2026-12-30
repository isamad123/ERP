#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Leave;

/// <summary>
/// The leave liability value (R-199, R-502) through the real API, the real settlement policy and a real PostgreSQL: FR-HRM-PAY-26 (the value is the settlement's own leave encashment
/// formula on the units the leave policy pays out), FR-HRM-LVE-10 (the people counted are the people of the balance summary, so a count equals its list), GHR-06 (money only with the
/// salary class, never a partial total, access-logged) and the rule that a missing rule is "cannot be valued", never zero.
/// <para><b>Every policy, formula and number here is FICTIONAL and for tests only</b> (AS-4, R-002).</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class LeaveLiabilityTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Liability = "/api/hrm/leave/liability";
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

    private async Task<Guid> TypeAsync(SettlementRig r)
    {
        var made = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code = SettlementRig.Code("TL"), nameI18n = new { en = "TEST leave", ur = "ٹیسٹ چھٹی" }, isPaid = true, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = false,
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task PolicyAsync(SettlementRig r, params (Guid Type, object? Encashment)[] listed)
    {
        var from = r.Today.AddYears(-10);
        var types = new List<object>();
        foreach (var (type, encashment) in listed)
        {
            var code = await _h.ScalarAsync<string>("select code from hrm.leave_types where id = $1", Ct, type);
            types.Add(encashment is null ? new { leaveType = code, entitlement = new { model = "manual" } } : (object)new { leaveType = code, entitlement = new { model = "manual" }, encashment });
        }

        var (policy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
    }

    private async Task<Guid> HireWithBalanceAsync(SettlementRig r, Guid type, decimal balance, decimal basic = 60_000m)
    {
        var (e, _) = await r.HireAsync(r.Today.AddYears(-3), basic);
        var entry = await _h.PostAsync(r.Hr, $"/api/hrm/employments/{e}/leave-ledger", new { leaveTypeId = type, kind = "opening", quantity = balance, entryDate = SettlementRig.Iso(r.Today), reason = "TEST taken over" }, Ct);
        Assert.True(entry.Status == HttpStatusCode.Created, entry.Body);
        return e;
    }

    private async Task<Guid> ReaderAsync(SettlementRig r, bool salaryClass)
    {
        var user = await _h.UserAsync(Ct);
        string[] permissions = [ "hrm.leave_reports.read", "hrm.leave_ledger.read", "hrm.employments.read", "hrm.compensation_assignments.read"];
        var role = salaryClass
            ? await _h.RoleAsync(Ct, permissions, [("*", "all")], [("*", "class:salary", "read_only")])
            : await _h.RoleAsync(Ct, permissions, [("*", "all")]);
        await _h.AssignAsync(user, role, null, r.Today.AddDays(-1), null, Ct);
        return user;
    }

    private static string Path(SettlementRig r) => $"{Liability}?companyId={r.Company}&leaveYear={r.Today.Year}";

    private static JsonElement ByEmployee(JsonElement answer, Guid employment, string employeeNo) =>
        answer.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("employmentId").GetGuid() == employment && i.GetProperty("employeeNo").GetString() == employeeNo);

    [Fact]
    public async Task FR_HRM_PAY_26_FR_HRM_LVE_10_GHR_06_each_case_is_valued_by_the_settlement_formula_or_listed_as_cannot_be_valued_never_zero()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var payable = await TypeAsync(r);
        var lapses = await TypeAsync(r);
        var unnamed = await TypeAsync(r);
        await PolicyAsync(r, (payable, new { cap = 10 }), (lapses, null));
        var valued = await HireWithBalanceAsync(r, payable, 13m);     // 10 payable x 60,000 / 30 = 20,000 (TEST ONLY)
        var notPayable = await HireWithBalanceAsync(r, lapses, 5m);   // the policy names the type and pays nothing out
        var noPolicy = await HireWithBalanceAsync(r, unnamed, 4m);    // no leave policy names the type
        var reader = await ReaderAsync(r, salaryClass: true);

        var answer = await _h.GetAsync(reader, Path(r), Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var summary = answer.Json.GetProperty("summary");
        Assert.Equal((3, 1, 1, 1), (summary.GetProperty("people").GetInt32(), summary.GetProperty("valued").GetInt32(), summary.GetProperty("notPayable").GetInt32(), summary.GetProperty("cannotValue").GetInt32()));
        Assert.Equal(3, answer.Json.GetProperty("total").GetInt32()); // the count equals the list
        Assert.True(summary.GetProperty("amountsShown").GetBoolean());
        var total = Assert.Single(summary.GetProperty("totals").EnumerateArray());
        Assert.Equal(20_000m, decimal.Parse(total.GetProperty("amount").GetString()!, CultureInfo.InvariantCulture));

        var e1 = answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("status").GetString() == "valued");
        Assert.Equal(20_000m, decimal.Parse(e1.GetProperty("amount").GetString()!, CultureInfo.InvariantCulture));
        var units = Assert.Single(e1.GetProperty("units").EnumerateArray());
        Assert.Equal(("13", "10"), (units.GetProperty("balance").GetString(), units.GetProperty("payable").GetString()));
        var e2 = answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("status").GetString() == "not_payable");
        Assert.Equal(JsonValueKind.Null, e2.GetProperty("amount").ValueKind);
        var e3 = answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("status").GetString() == "cannot_value");
        Assert.Equal("errors.hrm.leave.value.no_leave_policy", e3.GetProperty("reasonKey").GetString());
        Assert.Equal(JsonValueKind.Null, e3.GetProperty("amount").ValueKind); // never zero
        Assert.Equal(3, new[] { valued, notPayable, noPolicy }.Distinct().Count());

        // The same people as the balance summary the drill-down points to (FR-HRM-LVE-10).
        var balances = await _h.GetAsync(reader, $"/api/hrm/leave/reports/balance_summary?companyId={r.Company}&leaveYear={r.Today.Year}", Ct);
        Assert.Equal(answer.Json.GetProperty("total").GetInt32(), balances.Json.GetProperty("total").GetInt32());

        // The amount was access-logged for the reader (FR-KRN-AUD-02).
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.compensation_assignments' and actor_user_id = $1 and 'leave_liability.amount' = any(fields)", Ct, reader) > 0);
    }

    [Fact]
    public async Task FR_HRM_PAY_26_GHR_06_without_the_salary_class_units_and_counts_show_but_no_money_and_no_partial_total()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        var payable = await TypeAsync(r);
        await PolicyAsync(r, (payable, new { cap = 10 }));
        var e = await HireWithBalanceAsync(r, payable, 13m);
        var blind = await ReaderAsync(r, salaryClass: false);

        var answer = await _h.GetAsync(blind, Path(r), Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var summary = answer.Json.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("valued").GetInt32());
        Assert.False(summary.GetProperty("amountsShown").GetBoolean());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("totals").ValueKind);
        var item = ByEmployee(answer.Json, e, await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, e));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("amount").ValueKind);
        Assert.Equal("10", Assert.Single(item.GetProperty("units").EnumerateArray()).GetProperty("payable").GetString()); // the units still show

        // The page names people, so it stands in the access log like the report behind it (X3, R-3350).
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons' and action = 'view' and fields @> array['first_name']", Ct, blind));

        // No leave report permission: nothing at all.
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Path(r), Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_PAY_26_no_pay_rule_means_cannot_be_valued_with_the_reason_and_the_tile_leaves_the_value_to_this_answer_R_571()
    {
        var r = await SettlementRig.CreateAsync(_h, fx); // deliberately no final_settlement policy
        var payable = await TypeAsync(r);
        await PolicyAsync(r, (payable, new { cap = 10 }));
        await HireWithBalanceAsync(r, payable, 13m);
        var reader = await ReaderAsync(r, salaryClass: true);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.reports.hr.read", "hrm.employment_events.read"], [("*", "all")]), null, r.Today.AddDays(-1), null, Ct);

        var answer = await _h.GetAsync(reader, Path(r), Ct);
        Assert.Equal((1, 0, 1), (answer.Json.GetProperty("summary").GetProperty("people").GetInt32(), answer.Json.GetProperty("summary").GetProperty("valued").GetInt32(), answer.Json.GetProperty("summary").GetProperty("cannotValue").GetInt32()));
        var item = Assert.Single(answer.Json.GetProperty("items").EnumerateArray());
        Assert.Equal("errors.hrm.settlement.no_rule", item.GetProperty("reasonKey").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("amount").ValueKind);
        Assert.Equal(0, answer.Json.GetProperty("summary").GetProperty("totals").GetArrayLength()); // no total from people who could not be valued

        var tile = (await _h.GetAsync(reader, $"/api/hrm/hr-dashboard?companyId={r.Company}", Ct)).Json.GetProperty("tiles").GetProperty("leaveLiability");
        Assert.False(tile.TryGetProperty("valuation", out _)); // R-571: the dashboard shows units only; the value (and who cannot be valued) is this endpoint's answer
        Assert.Equal("leave_liability", tile.GetProperty("valuationDrill").GetProperty("code").GetString());
    }
}
