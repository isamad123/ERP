#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Payslips;

/// <summary>
/// The payroll reports of slice S1.40b through the real API: FR-HRM-PAY-29 (each report's totals equal the run's totals; the bank advice equals the payment lines; every code is a read view of existing
/// results), GHR-06 (no report without its permission; a person whose field security hides salary sees no amounts and is told how many rows were left out; an answer with amounts is in the access log) and
/// FR-ADM-DAT-04 (a report is exported as the person who asked, with the same rules).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayrollReportTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Reports = "/api/hrm/payroll-reports";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> ReportAsync(Guid user, string code, Guid run)
    {
        var got = await _h.GetAsync(user, $"{Reports}/{code}?runId={run}", Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);
        return got.Json;
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_29_every_report_adds_up_to_the_run_and_the_bank_advice_equals_the_payment_lines()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var made = await r.Pay.BatchesAsync(r.Run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var net = await _h.ScalarAsync<decimal>("select total_net from hrm.pay_runs where id = $1", Ct, r.Run);
        var gross = await _h.ScalarAsync<decimal>("select total_gross from hrm.pay_runs where id = $1", Ct, r.Run);
        var employer = await _h.ScalarAsync<decimal>("select total_employer from hrm.pay_runs where id = $1", Ct, r.Run);

        var catalogue = await _h.GetAsync(r.Officer, Reports, Ct);
        Assert.Equal(9, catalogue.Json.GetProperty("reports").GetArrayLength());

        var register = await ReportAsync(r.Officer, "register", r.Run);
        Assert.Equal(2, register.GetProperty("total").GetInt32());
        Assert.Equal(net, register.GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Equal(gross, register.GetProperty("totals").GetProperty("gross").GetDecimal());
        Assert.Equal(0, register.GetProperty("hiddenRows").GetInt32());

        var components = await ReportAsync(r.Officer, "component_summary", r.Run);
        Assert.Equal(gross, components.GetProperty("totals").GetProperty("earning").GetDecimal());

        var advice = await ReportAsync(r.Officer, "bank_advice", r.Run);
        Assert.Equal(net, advice.GetProperty("totals").GetProperty("amount").GetDecimal());
        Assert.Equal(2, advice.GetProperty("total").GetInt32());
        Assert.All(advice.GetProperty("rows").EnumerateArray(), row => Assert.StartsWith("****", row.GetProperty("account").GetString(), StringComparison.Ordinal)); // masked accounts only

        var departments = await ReportAsync(r.Officer, "department_costing", r.Run);
        Assert.Equal(gross + employer, departments.GetProperty("totals").GetProperty("total").GetDecimal());
        var centres = await ReportAsync(r.Officer, "cost_centre_costing", r.Run);
        Assert.Equal(gross + employer, centres.GetProperty("totals").GetProperty("total").GetDecimal());
        var cost = await ReportAsync(r.Officer, "employer_cost", r.Run);
        Assert.Equal(employer, cost.GetProperty("totals").GetProperty("employerCost").GetDecimal());

        var headcount = await ReportAsync(r.Officer, "headcount_reconciliation", r.Run);
        Assert.Equal(2, headcount.GetProperty("totals").GetProperty("inRun").GetInt32());
        Assert.Equal(2, headcount.GetProperty("totals").GetProperty("withResult").GetInt32());
        Assert.Equal(0, headcount.GetProperty("totals").GetProperty("withoutResult").GetInt32());

        var tax = await ReportAsync(r.Officer, "tax_summary", r.Run);
        Assert.Equal(2, tax.GetProperty("total").GetInt32());
        var statutory = await ReportAsync(r.Officer, "statutory_summary", r.Run);
        Assert.Equal(0, statutory.GetProperty("total").GetInt32()); // no statutory component flagged in this company: nothing is invented

        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1 and action = 'view'", Ct, r.Run) >= 1);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Officer, $"{Reports}/nonsense?runId={r.Run}", Ct)).Status);
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_29_GHR_06_no_report_without_its_permission_and_amounts_only_with_the_salary_class()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);

        // An employee, and an officer with the report right but without the salary class: no amounts, and the rows left out are counted.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(r.UserA, $"{Reports}/register?runId={r.Run}", Ct)).Status);
        var noSalary = await _h.UserAsync(Ct);
        await _h.AssignAsync(noSalary, await _h.RoleAsync(Ct, ["hrm.pay_reports.read", "hrm.pay_results.read", "hrm.pay_runs.read", "hrm.employments.read"], [("*", "all")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        var hidden = await ReportAsync(noSalary, "register", r.Run);
        Assert.Equal(0, hidden.GetProperty("total").GetInt32());
        Assert.Equal(2, hidden.GetProperty("hiddenRows").GetInt32());
        var netA = await r.Pay.NetAsync(r.Run, r.A);
        Assert.DoesNotContain(netA.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), hidden.GetRawText(), StringComparison.Ordinal);

        // The data scope applies: an officer scoped to nobody sees an empty report of a run.
        var scoped = await _h.UserAsync(Ct);
        await _h.AssignAsync(scoped, await _h.RoleAsync(Ct, ["hrm.pay_reports.read", "hrm.pay_results.read", "hrm.pay_runs.read", "hrm.employments.read"], [("hrm.pay_runs", "all"), ("hrm.pay_results", "own"), ("hrm.pay_result_lines", "own"), ("hrm.employments", "all")], [("*", "class:salary", "editable")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(0, (await ReportAsync(scoped, "register", r.Run)).GetProperty("total").GetInt32());
    }

    /// <summary>
    /// S1.52b (CR-130 b, R-525): the reports add up and page in the database. Pages of one row put together give the whole report with the same total and totals on
    /// every page, for each of the nine reports; and a person whose salary class covers part of the run (an all-company role without it, a role with it for their own
    /// result) is shown that part only, with the totals of that part and the rest counted as hidden, as resolving each row did.
    /// </summary>
    [Fact]
    public async Task S152b_R_525_FR_HRM_PAY_29_GHR_06_every_report_pages_in_the_database_and_shows_only_the_rows_the_salary_class_opens()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var made = await r.Pay.BatchesAsync(r.Run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        foreach (var code in new[] { "register", "component_summary", "bank_advice", "department_costing", "cost_centre_costing", "employer_cost", "headcount_reconciliation", "tax_summary", "statutory_summary" })
        {
            var whole = await ReportAsync(r.Officer, code, r.Run);
            var total = whole.GetProperty("total").GetInt32();
            var paged = new List<string>();
            for (var offset = 0; offset < total; offset++)
            {
                var got = await _h.GetAsync(r.Officer, $"{Reports}/{code}?runId={r.Run}&limit=1&offset={offset}", Ct);
                Assert.True(got.Status == HttpStatusCode.OK, got.Body);
                Assert.Equal(total, got.Json.GetProperty("total").GetInt32());
                Assert.Equal(whole.GetProperty("totals").GetRawText(), got.Json.GetProperty("totals").GetRawText());
                Assert.Single(got.Json.GetProperty("rows").EnumerateArray());
                paged.Add(got.Json.GetProperty("rows")[0].GetRawText());
            }

            Assert.Equal([.. whole.GetProperty("rows").EnumerateArray().Select(x => x.GetRawText())], paged);
        }

        // Employee A's user: every result of the company in scope without the salary class, the own result with it. Only A's amounts are shown and added up.
        string[] rights = ["hrm.pay_reports.read", "hrm.pay_results.read", "hrm.pay_result_lines.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.employments.read"];
        await _h.AssignAsync(r.UserA, await _h.RoleAsync(Ct, rights, [("*", "all")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(r.UserA, await _h.RoleAsync(Ct, rights, [("*", "all"), ("hrm.pay_results", "own"), ("hrm.pay_result_lines", "own")], [("*", "class:salary", "editable")]), null, r.Pay.Rig.Today.AddDays(-1), null, Ct);
        var netA = await r.Pay.NetAsync(r.Run, r.A);
        var mine = await ReportAsync(r.UserA, "register", r.Run);
        Assert.Equal(1, mine.GetProperty("total").GetInt32());
        Assert.Equal(1, mine.GetProperty("hiddenRows").GetInt32());
        Assert.Equal(netA, mine.GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Equal(1, mine.GetProperty("totals").GetProperty("employees").GetInt32());
        var numberA = await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, r.A);
        Assert.Equal([numberA], mine.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("employeeNo").GetString()));
        var grossA = await _h.ScalarAsync<decimal>("select gross from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, r.Run, r.A);
        Assert.Equal(grossA, (await ReportAsync(r.UserA, "component_summary", r.Run)).GetProperty("totals").GetProperty("earning").GetDecimal());
        var advice = await ReportAsync(r.UserA, "bank_advice", r.Run);
        Assert.Equal(netA, advice.GetProperty("totals").GetProperty("amount").GetDecimal());
        var headcount = await ReportAsync(r.UserA, "headcount_reconciliation", r.Run);
        Assert.Equal(2, headcount.GetProperty("totals").GetProperty("inRun").GetInt32()); // who is in the run is not salary class
        Assert.Equal(1, headcount.GetProperty("totals").GetProperty("paid").GetInt32() + headcount.GetProperty("totals").GetProperty("zeroOrNegativeNet").GetInt32());
    }

    [Fact]
    public async Task S140b_FR_HRM_PAY_29_FR_ADM_DAT_04_a_report_is_exported_as_the_person_who_asked()
    {
        var r = await PayslipRig.CreateAsync(_h, fx);
        var asked = await _h.PostAsync(r.Officer, "/api/itg/exports", new
        {
            source = "hrm.rpt_pay_register", query = new { runId = r.Run }, format = "csv", companyId = r.Pay.Rig.Company, language = "en", reason = "monthly payroll review",
            columns = new[] { "employeeNo", "name", "gross", "net" }.Select(c => new { field = c, label = c }).ToArray(),
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await rig.RunUntilIdleAsync(rig.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
        }

        Assert.Equal("done", (await _h.GetAsync(r.Officer, $"/api/itg/exports/{id}", Ct)).Json.GetProperty("status").GetString());
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(r.Officer));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        var csv = Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        foreach (var employment in new[] { r.A, r.B })
        {
            Assert.Contains(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment), csv, StringComparison.Ordinal);
        }

        // A person without the report right cannot ask.
        var denied = await _h.PostAsync(r.UserA, "/api/itg/exports", new { source = "hrm.rpt_pay_register", query = new { runId = r.Run }, format = "csv", companyId = r.Pay.Rig.Company, language = "en", columns = new[] { new { field = "net", label = "net" } } }, Ct);
        Assert.True(denied.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest, denied.Body);
    }
}
