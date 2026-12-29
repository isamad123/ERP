#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// The other places where a customer's class holds (FR-ADM-SEC-05): the costs of a requisition (R-3199), a file as its page (R-3204), the leave value and its tile (R-3205, R-3206), the strength of a unit planned by
/// headcount (R-3250), what one always sees of one's own (R-3251), and approvals, pay results and comparisons (R-3252).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ClosedFigureTests(TenancyFixture fx) : ClosedPagesRig(fx, "cpf")
{
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private static void Saved(Answer answer) => Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted, answer.Body);

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_REC_14_R3199_R3204_R3252_costs_of_hiring_funds_pay_results_and_comparisons_follow_the_class_on_their_pages_and_in_their_files()
    {
        var company = await _h.CompanyAsync(Ct);
        var request = await RowAsync("hrm.requisitions", company, ("status", "draft"), ("headcount", 7), ("position_id", null), ("grade_id", null));
        await RowAsync("hrm.requisition_costs", company, ("requisition_id", request), ("amount", 750m), ("currency_code", "PKR"));
        var fund = await RowAsync("hrm.company_contributions", company, ("status", "approved"), ("entered_by", _writer), ("approved_by", _reader), ("approved_at", _h.Clock.UtcNow), ("liability", 900m), ("distributed", 600m), ("undistributed", 300m), ("rate", 0.05m));
        var run = await RowAsync("hrm.parallel_runs", company, ("tolerance_percent", 1.5m));
        var result = await _h.RowAsync("hrm.pay_results", company, new Dictionary<string, object?> { ["paid_days"] = 26m, ["worked_days"] = 25m }, Ct);
        var score = await _h.RowAsync("hrm.assessments", company, new Dictionary<string, object?> { ["score"] = 8m, ["max_score"] = 10m }, Ct);
        var card = await _h.RowAsync("hrm.scorecards", company, new Dictionary<string, object?> { ["status"] = "draft" }, Ct);
        await _h.ExecAsync("update hrm.scorecards set status = 'submitted', overall = 4, recommendation = 'yes', submitted_at = now() where id = $1", Ct, card["id"]!);

        (string Table, string Field, string Path, string[] Names)[] pages =
        [
            ("hrm.requisition_costs", "amount", $"/api/hrm/recruitment/requisitions/{request}/costs", ["amount"]),
            ("hrm.requisition_costs", "amount", $"/api/hrm/recruitment/reports/cost_per_hire?companyId={company}", ["totalCost"]),
            ("hrm.requisitions", "headcount", $"/api/hrm/recruitment/requisitions/{request}/check", ["asked"]),
            ("hrm.parallel_runs", "tolerance_percent", $"/api/hrm/parallel-runs/{run}", ["tolerancePercent"]),
            ("hrm.pay_results", "paid_days", $"/api/hrm/pay-runs/{result["pay_run_id"]}/results", ["paidDays"]),
            ("hrm.assessments", "score", $"/api/hrm/recruitment/applications/{score["application_id"]}/assessments", ["score"]),
            ("hrm.scorecards", "overall", $"/api/hrm/recruitment/applications/{card["application_id"]}/scorecards", ["overall", "average"]),
        ];
        Task<string> CostsAsync(Guid user) => ExportAsync(user, "hrm.rpt_rec_cost_per_hire", new { companyId = company }, company, "requisitionNo", "totalCost");
        Task<string> FundsAsync(Guid user) => ExportAsync(user, "hrm.company_fund_payable", new { companyId = company }, company, "fundCode", "liability", "distributed");

        foreach (var page in pages)
        {
            await ShowsAsync(_plain, page.Path, true, page.Names);
        }

        Assert.Contains(",750", await CostsAsync(_plain), StringComparison.Ordinal);
        Assert.Contains(",900", await FundsAsync(_plain), StringComparison.Ordinal);

        foreach (var (table, field) in pages.Select(p => (p.Table, p.Field)).Distinct())
        {
            await ClassAsync(table, field);
        }

        await ClassAsync("hrm.company_contributions", "liability", "distributed", "undistributed");

        foreach (var page in pages)
        {
            await ShowsAsync(_plain, page.Path, false, page.Names);
            await ShowsAsync(_reader, page.Path, true, page.Names);
        }

        await ShowsAsync(_plain, $"/api/hrm/company-funds/{fund}", false, "liability", "distributed", "undistributed");
        var (costs, funds) = (await CostsAsync(_plain), await FundsAsync(_plain));
        // Under the first line, which names who made the file and where, only the column without a class is left: no line has a second value.
        Assert.True(costs.Split('\n')[1].Trim() == "requisitionNo" && !costs.Split('\n')[1..].Any(l => l.Contains(',', StringComparison.Ordinal)), costs);
        Assert.True(funds.Split('\n')[1].Trim() == "fundCode" && funds.Split('\n')[1..].Length > 1 && !funds.Split('\n')[1..].Any(l => l.Contains(',', StringComparison.Ordinal)), funds);
        Assert.Contains(",750", await CostsAsync(_reader), StringComparison.Ordinal);
        Assert.Contains(",900", await FundsAsync(_reader), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_POS_03_R3250_a_unit_planned_by_headcount_does_not_say_how_many_people_have_a_grade()
    {
        var company = await _h.CompanyAsync(Ct);
        Saved(await _h.PutAsync(_admin, "/api/cfg/settings/hrm.org.model", new { layer = "company", scopeId = company, value = "headcount", reason = "test" }, Ct));
        var place = await _h.PlaceAsync(company, Ct);
        var (one, two) = (await RowAsync("hrm.grades", company), await RowAsync("hrm.grades", company));
        Saved(await _h.PostAsync(_plain, "/api/hrm/headcount-budgets", new { companyId = company, orgUnitId = place.OrgUnit, gradeId = one, sanctionedCount = 3, validFrom = Iso(_h.Today.AddDays(-400)) }, Ct));
        await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "One", gradeId = one });
        await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Two", gradeId = two });
        var report = $"/api/hrm/strength-report?companyId={company}";
        await ShowsAsync(_plain, report, true, "filled", "vacant", "gradeCode");

        await ClassAsync("hrm.employment_assignments", "grade_id");

        await ShowsAsync(_plain, report, false, "filled", "vacant", "over", "gradeCode");
        await ShowsAsync(_plain, report, true, "sanctioned");
        await ShowsAsync(_reader, report, true, "filled", "vacant", "gradeCode");
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_LVE_04_R3205_R3206_R3251_R3252_leave_in_days_follows_the_class_and_stays_open_to_the_person_and_to_who_decides()
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);
        var start = today.AddDays(10);
        while (start.DayOfWeek != DayOfWeek.Monday || start.AddDays(7).Year != start.Year)
        {
            start = start.AddDays(1);
        }

        var company = await _h.CompanyAsync(Ct);
        var place = await _h.PlaceAsync(company, Ct);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var (user, managerUser) = (await _h.UserAsync(Ct, null, "employee"), await _h.UserAsync(Ct, null, "line_manager"));
        var manager = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Lead" });
        var person = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", managerEmploymentId = manager });
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, person, user);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, manager, managerUser);
        var type = await _h.PostAsync(hr, "/api/hrm/leave-types", new { companyId = company, code = "CPL", nameI18n = new { en = "Leave", ur = "چھٹی" }, isPaid = true, counting = "calendar_days", unit = "day", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false }, Ct);
        Saved(type);
        var leave = type.Json.GetProperty("id").GetGuid();
        var from = new DateOnly(today.Year - 3, 1, 1);
        var (policy, _) = await _h.ActivePolicyAsync(hr, company, "leave", new { types = new[] { new { leaveType = "CPL", entitlement = new { model = "manual" } }, new { leaveType = "CPH", entitlement = new { model = "manual" } } } }, from, Ct);
        Saved(await _h.ActivateSetAsync(hr, company, "leave", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }])));
        Saved(await _h.PostAsync(hr, $"/api/hrm/employments/{person}/leave-ledger", new { leaveTypeId = leave, kind = "grant", quantity = 20m, entryDate = Iso(new DateOnly(start.Year, 1, 1)), reason = "TEST" }, Ct));

        // Leave in hours says its hours in the title (R-3236): the same rule holds for them.
        Saved(await _h.PutAsync(_admin, "/api/cfg/settings/hrm.leave.hours_per_day", new { layer = "company", scopeId = company, value = 8, reason = "test" }, Ct));
        var hourly = await _h.PostAsync(hr, "/api/hrm/leave-types", new { companyId = company, code = "CPH", nameI18n = new { en = "Short leave", ur = "مختصر چھٹی" }, isPaid = false, counting = "hours", unit = "hour", requiresDocument = false, isCompOff = false, isUnpaidDeduction = false }, Ct);
        Saved(hourly);

        object Ask(int days, bool submit) => new { leaveTypeId = leave, startDate = Iso(start), endDate = Iso(start.AddDays(days - 1)), submit };
        var sent = await _h.PostAsync(user, "/api/hrm/leave-requests", Ask(3, true), Ct);
        Saved(sent);
        var request = await _h.ScalarAsync<Guid>("select id from hrm.leave_requests where employment_id = $1", Ct, person);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.leave_requests where id = $1", Ct, request);
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending'", Ct, instance);
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            var monitor = await AccessHarness.ScalarAsync<string[]>(c, "select array_agg(code) from iam.permissions where code like 'wf.%read'", Ct);
            await _h.AssignAsync(_plain, await _h.RoleAsync(Ct, monitor, [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
        }

        var off = await _h.PostAsync(user, "/api/hrm/leave-requests", new { leaveTypeId = hourly.Json.GetProperty("id").GetGuid(), startDate = Iso(start.AddDays(14)), hours = 2m }, Ct);
        Saved(off);
        var inHours = $"/api/wf/instances/{await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.leave_requests where id = $1", Ct, off.Json.GetProperty("id").GetGuid())}";

        var details = $"/api/hrm/leave-requests/{request}/details";
        var liability = $"/api/hrm/leave/liability?companyId={company}";
        var board = $"/api/hrm/hr-dashboard?companyId={company}";
        async Task<bool> TileAsync(Guid who) => (await OkAsync(who, board)).Json.GetProperty("tiles").GetProperty("leaveLiability").GetProperty("available").GetBoolean();
        async Task<bool> NamesDaysAsync(Guid who, string path) => (await OkAsync(who, path)).Body.Contains("3 days", StringComparison.Ordinal);
        await ShowsAsync(_plain, details, true, "days", "balance");
        Assert.True(await TileAsync(_plain));
        Assert.True(await NamesDaysAsync(_plain, $"/api/wf/instances/{instance}"));

        Assert.Contains("2 hours", (await OkAsync(_plain, inHours)).Body, StringComparison.Ordinal);
        await ClassAsync("hrm.leave_requests", "hours"); // the hours alone: neither the title nor the values say them
        await ShowsAsync(_plain, inHours, false, "hours");
        Assert.DoesNotContain("2 hours", (await OkAsync(_plain, inHours)).Body, StringComparison.Ordinal);

        await ClassAsync("hrm.leave_requests", "days");
        await ClassAsync("hrm.leave_request_days", "quantity");
        await ClassAsync("hrm.leave_ledger", "quantity");

        await ShowsAsync(_plain, details, false, "days", "balance", "quantity");
        await ShowsAsync(_reader, details, true, "days", "balance", "quantity");
        await ShowsAsync(user, details, true, "days", "balance", "quantity"); // their own request
        var preview = await _h.PostAsync(user, "/api/hrm/leave-requests/preview", new { leaveTypeId = leave, startDate = Iso(start.AddDays(7)), endDate = Iso(start.AddDays(8)) }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK && Shown(preview.Json).IsSupersetOf(["total", "balance", "quantity"]), preview.Body);
        var others = await _h.PostAsync(_plain, "/api/hrm/leave-requests/preview", new { employmentId = person, leaveTypeId = leave, startDate = Iso(start.AddDays(7)), endDate = Iso(start.AddDays(8)) }, Ct);
        Assert.True(others.Status == HttpStatusCode.OK && !Shown(others.Json).Overlaps(["total", "balance", "quantity"]), others.Body);

        // A request of one's own named beside somebody else's employment does not make the answer one's own.
        var place2 = await HireAsync(company, place, new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Clerk" });
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, place2, _plain);
        var own = (await _h.RowAsync("hrm.leave_requests", company, new Dictionary<string, object?> { ["employment_id"] = place2, ["leave_type_id"] = leave, ["status"] = "draft" }, Ct))["id"];
        foreach (var body in new object[] { new { requestId = own, employmentId = person, leaveTypeId = leave, startDate = Iso(start.AddDays(7)), endDate = Iso(start.AddDays(8)) }, new { modifiesRequestId = own, employmentId = person, leaveTypeId = leave, startDate = Iso(start.AddDays(7)), endDate = Iso(start.AddDays(8)) } })
        {
            var beside = await _h.PostAsync(_plain, "/api/hrm/leave-requests/preview", body, Ct);
            Assert.False(Shown(beside.Json).Overlaps(["total", "balance", "quantity"]), beside.Body);
        }

        // What is worked out from the days says that it is not available.
        Assert.True((await OkAsync(_plain, liability)).Json.GetProperty("summary").GetProperty("notAvailable").GetBoolean());
        Assert.False((await OkAsync(_reader, liability)).Json.GetProperty("summary").TryGetProperty("notAvailable", out _));
        Assert.False(await TileAsync(_plain));
        Assert.True(await TileAsync(_reader));

        // The approval: no title says the days; who decides and the person read them, somebody else only with the right.
        foreach (var (who, path, reads) in new[] { (_plain, $"/api/wf/instances/{instance}", false), (managerUser, $"/api/wf/tasks/{task}", true), (user, $"/api/wf/my-requests", false) })
        {
            Assert.False(await NamesDaysAsync(who, path), path);
            if (reads)
            {
                await ShowsAsync(who, path, true, "days");
            }
        }

        await ShowsAsync(_plain, $"/api/wf/instances/{instance}", false, "days");

        // R-3433: approved leave still to come and what a change gives back are figures of the balance. A preview about somebody else's request names no employment and is not the caller's own for that.
        Saved(await _h.PostAsync(managerUser, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct));
        var balances = $"/api/hrm/employments/{person}/leave-balances";
        await ShowsAsync(_plain, balances, false, "balance", "approvedAhead", "afterApproved");
        await ShowsAsync(_reader, balances, true, "balance", "approvedAhead", "afterApproved");
        await ShowsAsync(user, "/api/hrm/my/leave-balances", true, "balance", "approvedAhead", "afterApproved");
        foreach (var (who, sees) in new[] { (_plain, false), (user, true) })
        {
            var change = await _h.PostAsync(who, "/api/hrm/leave-requests/preview", new { modifiesRequestId = request, leaveTypeId = leave, startDate = Iso(start), endDate = Iso(start.AddDays(1)) }, Ct);
            var shown = Shown(change.Json);
            Assert.True(change.Status == HttpStatusCode.OK && (sees ? shown.IsSupersetOf(["total", "balance", "returned", "after"]) : !shown.Overlaps(["total", "balance", "returned", "after", "quantity"])), change.Body);
        }
    }

    [Fact]
    public async Task FR_ADM_SEC_05_FR_HRM_EXP_01_R3251_a_person_sees_the_quantity_and_the_rate_on_their_own_claim()
    {
        var company = await _h.CompanyAsync(Ct);
        var user = await _h.UserAsync(Ct, null, "employee");
        var claim = await _h.RowAsync("hrm.expense_claims", company, new Dictionary<string, object?> { ["status"] = "approved" }, Ct);
        await RowAsync("hrm.expense_claim_lines", company, ("claim_id", claim["id"]), ("quantity", 12m), ("exchange_rate", 281.5m));
        await _h.ExecAsync("update hrm.employments set user_ref = $2, status = 'active' where id = $1", Ct, claim["employment_id"], user);
        var detail = $"/api/hrm/expense-claims/{claim["id"]}/detail";
        await ShowsAsync(_plain, detail, true, "quantity", "exchangeRate");

        await ClassAsync("hrm.expense_claim_lines", "quantity", "exchange_rate");

        await ShowsAsync(_plain, detail, false, "quantity", "exchangeRate");
        await ShowsAsync(_reader, detail, true, "quantity", "exchangeRate");
        await ShowsAsync(user, detail, true, "quantity", "exchangeRate");
    }
}
