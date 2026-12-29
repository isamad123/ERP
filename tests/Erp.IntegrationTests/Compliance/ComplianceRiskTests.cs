using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Compliance;

/// <summary>
/// The compliance risk dashboard (slice S1.75c item 8; FR-HRM-CPL-03) through the real API and a real PostgreSQL: the flags of the latest run of a pay group, an expired contract and an overdue filing are
/// counted and listed; a category the caller may not read is "not available", never zero; the caller needs the dashboard permission. No statutory value: the flags are set the way validation leaves them.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class ComplianceRiskTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Risk = "/api/hrm/compliance/risk";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> ViewerAsync(Guid company, params string[] rights)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, rights, [("*", "all")], []), null, DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-1), null, Ct);
        return user;
    }

    private static readonly string[] TaxIds = ["national_tax_no"];

    private static JsonElement Category(JsonElement body, string code) =>
        body.GetProperty("categories").EnumerateArray().Single(c => c.GetProperty("code").GetString() == code);

    [Fact]
    public async Task S175c_FR_HRM_CPL_03_the_dashboard_counts_flags_expired_contracts_and_overdue_filings_and_never_shows_zero_for_what_the_caller_cannot_read()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null));
        var late = await rig.HireAsync(from);
        var plain = await rig.HireAsync(from);
        foreach (var e in new[] { late, plain })
        {
            await rig.PayAsync(e, structure, rig.Period.Start.AddDays(-120), (basic.Id, 50_000m));
        }

        var run = await rig.RunAsync();
        await rig.AskAsync(run);
        await rig.RunJobsAsync();

        // G6 (line B43, R-3287): nothing was validated yet and the wage check is off, so a zero is not "nothing found".
        var asker = await ViewerAsync(rig.Company, "hrm.compliance_risk.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read");
        async Task<(int Count, string? Reason, int Left)> SaidAsync(string code)
        {
            var c = Category((await _h.GetAsync(asker, Risk + "?companyId=" + rig.Company, Ct)).Json, code);
            return (c.GetProperty("count").GetInt32(), c.GetProperty("reason").GetString(), c.GetProperty("uncheckedPayGroups").GetInt32());
        }

        Assert.Equal((0, "not_set_up", 1), await SaidAsync("minimum_wage"));
        Assert.Equal((0, "not_checked", 1), await SaidAsync("missing_registration"));
        await rig.SettingAsync("hrm.pay.minimum_wage_check", "warn");
        Assert.Equal((0, "not_checked", 1), await SaidAsync("minimum_wage"));
        await _h.ExecAsync("update hrm.pay_runs set status = 'validated' where id = $1", Ct, run);
        Assert.Equal((0, null, 0), await SaidAsync("minimum_wage"));
        Assert.Equal((0, null, 0), await SaidAsync("missing_registration"));
        Assert.Equal((0, "tax_id_not_set_up", 0), await SaidAsync("missing_statutory_id"));
        await rig.SettingAsync("hrm.pay.tax_id_kinds", TaxIds);
        Assert.Equal((0, null, 0), await SaidAsync("missing_statutory_id"));

        // The validation's own result is set the way it leaves it: one warning, one accepted warning.
        await _h.ExecAsync("update hrm.pay_run_employees set validation_flags = array['below_minimum_wage', 'accepted:missing_tax_id'] where pay_run_id = $1 and employment_id = $2", Ct, run, late);
        await _h.ExecAsync("update hrm.employments set expected_end_date = $2 where id = $1", Ct, late, rig.Today.AddDays(-3));

        var obligation = await _h.PostAsync(rig.Hr, "/api/hrm/compliance/obligations", new
        {
            companyId = rig.Company, code = "RSK" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), name = new { en = "Risk filing", ur = "خطرہ فائلنگ" }, authority = "Test authority",
            recurrence = new { frequency = "monthly", anchorMonth = 1, dueMonthsAfter = 1, dueDay = 15 },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, obligation.Status);
        var task = await _h.ScalarAsync<Guid>("select id from hrm.compliance_tasks where obligation_id = $1 order by due_date limit 1", Ct, obligation.Json.GetProperty("id").GetGuid());
        await _h.ExecAsync("update hrm.compliance_tasks set due_date = $2 where id = $1", Ct, task, rig.Today.AddDays(-5));

        var viewer = await ViewerAsync(rig.Company, "hrm.compliance_risk.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.employments.read", "hrm.compliance_tasks.read");
        var got = await _h.GetAsync(viewer, Risk + "?companyId=" + rig.Company, Ct);
        Assert.True(got.Status == HttpStatusCode.OK, got.Body);

        var wage = Category(got.Json, "minimum_wage");
        Assert.True(wage.GetProperty("available").GetBoolean());
        Assert.Equal(1, wage.GetProperty("count").GetInt32());
        Assert.Equal(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, late), wage.GetProperty("items")[0].GetProperty("employeeNo").GetString());
        Assert.Equal(1, Category(got.Json, "missing_statutory_id").GetProperty("count").GetInt32()); // an accepted flag is still a risk
        Assert.Equal(0, Category(got.Json, "missing_registration").GetProperty("count").GetInt32());
        Assert.Equal(1, Category(got.Json, "expired_contract").GetProperty("count").GetInt32());
        var filing = Category(got.Json, "overdue_filing");
        Assert.Equal(1, filing.GetProperty("count").GetInt32());
        Assert.Equal(5, filing.GetProperty("items")[0].GetProperty("daysOverdue").GetInt32());

        // Without the right to read pay runs the three flag categories are not available (never zero).
        var noPay = await ViewerAsync(rig.Company, "hrm.compliance_risk.read", "hrm.employments.read", "hrm.compliance_tasks.read");
        var partial = await _h.GetAsync(noPay, Risk + "?companyId=" + rig.Company, Ct);
        Assert.Equal(HttpStatusCode.OK, partial.Status);
        Assert.False(Category(partial.Json, "minimum_wage").GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Category(partial.Json, "minimum_wage").GetProperty("count").ValueKind);
        Assert.True(Category(partial.Json, "expired_contract").GetProperty("available").GetBoolean());

        // Without the dashboard permission: refused.
        var nobody = await ViewerAsync(rig.Company, "hrm.pay_runs.read");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, Risk, Ct)).Status);
    }

    /// <summary>R-3492 and R-3498 (G6, line B43): only a validation counts as "checked", never a mark on an employee, and a company where the wage check is off is named beside the count of the others.</summary>
    [Fact]
    public async Task G6_FR_HRM_CPL_03_an_excluded_employee_is_no_proof_of_a_validation_and_a_company_without_the_wage_check_is_named()
    {
        var rigs = new List<(PayRunRig Rig, Guid Run, Guid First)>();
        for (var i = 0; i < 2; i++)
        {
            var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
            var from = rig.Period.Start.AddDays(-400);
            var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
            var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
            var people = new[] { await rig.HireAsync(from), await rig.HireAsync(from) };
            foreach (var e in people)
            {
                await rig.PayAsync(e, structure, from, (basic.Id, 50_000m));
            }

            var run = await rig.RunAsync();
            await rig.AskAsync(run);
            await rig.RunJobsAsync();
            rigs.Add((rig, run, people[0]));
        }

        var (on, off) = (rigs[0], rigs[1]);
        await on.Rig.SettingAsync("hrm.pay.minimum_wage_check", "warn");
        var viewer = await _h.UserAsync(Ct);
        var both = await _h.ScopeAsync("companies", new { company_ids = new[] { on.Rig.Company, off.Rig.Company } }, Ct);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.compliance_risk.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read"], [("*", both)], []), null, DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime).AddDays(-1), null, Ct);
        async Task<JsonElement> SaidAsync(string code, Guid? company) => Category((await _h.GetAsync(viewer, Risk + (company is { } id ? "?companyId=" + id : string.Empty), Ct)).Json, code);
        static string? Reason(JsonElement c) => c.GetProperty("reason").GetString();

        // Calculated and one person taken out: nobody was checked yet.
        var excluded = await _h.PostAsync(on.Rig.Manager, $"{PayRunRig.Runs}/{on.Run}/flags/resolve", new { action = "exclude", employmentIds = new[] { on.First }, reason = "TEST" }, Ct);
        Assert.True(excluded.Status == HttpStatusCode.OK, excluded.Body);
        Assert.True(await _h.ScalarAsync<bool>("select cardinality(validation_flags) > 0 from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, on.Run, on.First));
        Assert.Equal("not_checked", Reason(await SaidAsync("minimum_wage", on.Rig.Company)));
        Assert.Equal("not_checked", Reason(await SaidAsync("missing_registration", on.Rig.Company)));

        // The validation stops here (no payout account), and is a validation all the same. What an earlier one said about somebody taken out since is no risk of this run.
        await _h.ExecAsync("update hrm.pay_run_employees set validation_flags = validation_flags || array['contribution_not_registered'] where pay_run_id = $1 and employment_id = $2", Ct, on.Run, on.First);
        foreach (var r in rigs)
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Rig.Manager, $"{PayRunRig.Runs}/{r.Run}/validate", null, Ct)).Status);
        }

        var registered = await SaidAsync("missing_registration", on.Rig.Company);
        Assert.Equal((null, 0), (Reason(registered), registered.GetProperty("count").GetInt32()));
        Assert.Null(Reason(await SaidAsync("minimum_wage", on.Rig.Company)));

        // Both companies in one view: the one where the check is off is named.
        var wage = await SaidAsync("minimum_wage", null);
        Assert.Equal("not_set_up_somewhere", Reason(wage));
        Assert.Equal([off.Rig.Company], wage.GetProperty("notSetUpCompanies").EnumerateArray().Select(c => c.GetGuid()));
        Assert.Equal("not_set_up", Reason(await SaidAsync("minimum_wage", off.Rig.Company)));

        // Worked out again since: not checked any more.
        await on.Rig.AskAsync(on.Run, "recalculate", new { reason = "TEST" });
        await on.Rig.RunJobsAsync();
        Assert.Equal("not_checked", Reason(await SaidAsync("missing_registration", on.Rig.Company)));
    }
}
