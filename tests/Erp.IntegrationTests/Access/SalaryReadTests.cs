using System.Net;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.84b (R-2297; GHR-06, FR-KRN-IAM-12, -13; review S1.86 H1): a payroll right held for one company, or for one's own pay, shows nothing of anybody else. Each person of the finding is
/// compared with the same person without that right: with it, no page about somebody it does not cover shows an amount more.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SalaryReadTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Mark = "987654"; // every amount of the other person starts with it
    private const int Year = 2025;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The pages about one person's pay: the hand-written ones the review names and their neighbours. Each holds a planted amount; the control of the first test proves it.</summary>
    private static string[] Pages(Guid employment, Guid company, Guid component) =>
    [
        $"/api/hrm/rewards/{employment}/{Year}", $"/api/hrm/comp/allowance-report?companyId={company}", $"/api/hrm/comp/band-report?companyId={company}&basisComponentId={component}",
        $"/api/hrm/comp/benefit-enrollments?companyId={company}", $"/api/hrm/employments/{employment}/previous-employer-income", $"/api/hrm/learning/bonds?employmentId={employment}",
        $"/api/hrm/pf/accounts?companyId={company}", "/api/hrm/loans?limit=200", "/api/hrm/retro-adjustment-views", "/api/hrm/compensation-assignments?limit=200", "/api/hrm/compensation-lines?limit=200",
        "/api/hrm/pay-results?limit=200",
    ];

    /// <summary>Pages that show no amount here or one worked out from a policy: what counts is that they open no more than before.</summary>
    private static string[] Others(Guid employment) =>
        [$"/api/hrm/employments/{employment}/gratuity", $"/api/hrm/employments/{employment}/bank-accounts", $"/api/hrm/employments/{employment}/statutory-registrations"];

    /// <summary>One person's pay in every table the pages read; returns the pay component of the salary.</summary>
    private async Task<Guid> PayAsync(Guid company, Guid employment)
    {
        const decimal Amount = 987654.32m;
        var start = _h.Today.AddDays(-300);
        async Task<Guid> RowAsync(string table, Dictionary<string, object?> values) => (Guid)(await _h.RowAsync(table, company, values, Ct))["id"]!;
        var component = await RowAsync("hrm.pay_components", new() { ["kind"] = "earning" });
        var structure = await RowAsync("hrm.salary_structures", new() { ["currency_code"] = "PKR" });
        var assignment = await RowAsync("hrm.compensation_assignments", new()
        {
            ["employment_id"] = employment, ["structure_id"] = structure, ["valid_from"] = start, ["valid_to"] = null, ["gross_amount"] = Amount, ["currency_code"] = "PKR",
        });
        await RowAsync("hrm.compensation_lines", new() { ["assignment_id"] = assignment, ["component_id"] = component, ["amount"] = Amount, ["percent"] = null, ["formula"] = null });
        var run = await RowAsync("hrm.pay_runs", new() { ["status"] = "calculated", ["kind"] = "regular" });
        var period = await _h.ScalarAsync<Guid>("select pay_period_id from hrm.pay_runs where id = $1", Ct, run);
        await RowAsync("hrm.pay_results", new() { ["pay_run_id"] = run, ["employment_id"] = employment, ["pay_period_id"] = period, ["gross"] = Amount, ["deductions"] = 0m, ["net"] = Amount, ["tax_year"] = Year });
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run); // rewards add up final runs only
        await RowAsync("hrm.benefit_enrollments", new() { ["employment_id"] = employment, ["valid_from"] = start, ["valid_to"] = null, ["employee_premium"] = Amount, ["employer_premium"] = Amount });
        await RowAsync("hrm.previous_employer_income", new() { ["employment_id"] = employment, ["taxable_income"] = Amount, ["tax_deducted"] = 1m });
        await RowAsync("hrm.training_bonds", new() { ["employment_id"] = employment, ["status"] = "active", ["bond_amount"] = Amount, ["recovered_amount"] = null });
        await RowAsync("hrm.loans", new() { ["employment_id"] = employment, ["status"] = "applied", ["principal"] = Amount });
        await RowAsync("hrm.retro_adjustments", new() { ["employment_id"] = employment, ["status"] = "pending", ["amount"] = Amount, ["applied_in_run_id"] = null });
        var account = await RowAsync("hrm.provident_fund_accounts", new() { ["employment_id"] = employment, ["status"] = "active", ["closed_on"] = null });
        await RowAsync("hrm.provident_fund_ledger", new() { ["account_id"] = account, ["kind"] = "employee_contribution", ["amount"] = Amount });
        return component;
    }

    private async Task<Dictionary<string, (HttpStatusCode Status, string Body)>> ReadAsync(Guid user, Guid employment, Guid company, Guid component)
    {
        var read = new Dictionary<string, (HttpStatusCode, string)>(StringComparer.Ordinal);
        foreach (var page in Pages(employment, company, component).Concat(Others(employment)))
        {
            var answer = await _h.GetAsync(user, page, Ct);
            read[page] = (answer.Status, answer.Body);
        }

        return read;
    }

    private static List<string> More(Dictionary<string, (HttpStatusCode Status, string Body)> without, Dictionary<string, (HttpStatusCode Status, string Body)> with) =>
        [.. with.Where(p => (p.Value.Body.Contains(Mark, StringComparison.Ordinal) && !without[p.Key].Body.Contains(Mark, StringComparison.Ordinal))
                || (p.Key.Contains("/rewards/", StringComparison.Ordinal) && p.Value.Status == HttpStatusCode.OK && without[p.Key].Status != HttpStatusCode.OK)).Select(p => p.Key)];

    [Fact]
    public async Task R2297_GHR_06_a_payroll_right_for_another_company_shows_no_salary_of_this_one()
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (someone, _) = await org.HireAsync();
        var component = await PayAsync(org.Company, someone);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var both = await _h.UserAsync(Ct, null, "hr_admin");
        var elsewhere = await _h.CompanyAsync(Ct);
        await _h.AssignAsync(both, await _h.RoleIdAsync("payroll_officer", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(both, await _h.RoleIdAsync("payroll_manager", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        Assert.Empty(More(await ReadAsync(hr, someone, org.Company, component), await ReadAsync(both, someone, org.Company, component)));

        // The control: payroll of this company sees the amount on every page, so what is missing above is missing by the rules.
        var payroll = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.AssignAsync(payroll, await _h.RoleIdAsync("payroll_officer", Ct), org.Company, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(payroll, await _h.RoleIdAsync("payroll_manager", Ct), org.Company, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(payroll, await _h.RoleAsync(Ct, ["hrm.training_bonds.read"], [("*", "all")], [("*", "class:salary", "read_only")]), org.Company, _h.Today.AddDays(-1), null, Ct); // no payroll role reads bonds
        var seen = await ReadAsync(payroll, someone, org.Company, component);
        Assert.Empty(Pages(someone, org.Company, component).Where(p => !seen[p].Body.Contains(Mark, StringComparison.Ordinal)).Select(p => $"{p}: {seen[p].Status} {seen[p].Body[..Math.Min(300, seen[p].Body.Length)]}"));
    }

    [Theory]
    [InlineData(false)] // the shipped roles alone: every line manager is an employee, whose role reads their own pay
    [InlineData(true)] // and a role of the customer for one's own salary
    public async Task R2297_GHR_06_a_right_to_ones_own_pay_shows_a_line_manager_no_salary_of_the_team(bool ownSalary)
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, user) = await org.HireAsync("line_manager");
        var (member, _) = await org.HireAsync(manager: manager);
        var component = await PayAsync(org.Company, member);
        var without = await ReadAsync(user, member, org.Company, component);
        await _h.AssignAsync(user, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        if (ownSalary)
        {
            await _h.AssignAsync(user, await _h.RoleAsync(Ct,
                ["hrm.pay.compensation.read", "hrm.pay.gratuity.read", "hrm.compensation_assignments.read", "hrm.compensation_lines.read", "hrm.pay_results.read", "hrm.comp.allowances.read", "hrm.comp.rewards.read", "hrm.retro_adjustments.read",
                 "hrm.salary_bands.read", "hrm.benefit_enrollments.read", "hrm.previous_employer_income.read", "hrm.training_bonds.read", "hrm.loans.read", "hrm.provident_fund_accounts.read", "hrm.provident_fund_ledger.read"],
                [("*", "own")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        }

        Assert.Empty(More(without, await ReadAsync(user, member, org.Company, component)));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, $"/api/hrm/rewards/{manager}/{Year}", Ct)).Status); // their own stays
    }
}
