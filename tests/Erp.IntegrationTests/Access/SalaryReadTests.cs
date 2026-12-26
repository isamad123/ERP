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

    /// <summary>The pages about one person's pay: the hand-written ones the review names and their neighbours.</summary>
    private static string[] Pages(Guid employment, Guid company) =>
    [
        $"/api/hrm/employments/{employment}/gratuity", $"/api/hrm/rewards/{employment}/{Year}", $"/api/hrm/employments/{employment}/bank-accounts",
        $"/api/hrm/employments/{employment}/statutory-registrations", $"/api/hrm/comp/benefit-enrollments?companyId={company}", $"/api/hrm/comp/allowance-report?companyId={company}",
        $"/api/hrm/comp/band-report?companyId={company}", $"/api/hrm/loans?employmentId={employment}", $"/api/hrm/retro-adjustment-views", "/api/hrm/salary-hold-views", $"/api/hrm/settlements?employmentId={employment}",
        $"/api/hrm/compensation-assignments?limit=200", "/api/hrm/compensation-lines?limit=200", "/api/hrm/pay-results?limit=200", $"/api/hrm/employments/{employment}/previous-employer-income",
    ];

    private async Task<Guid> PayAsync(Guid company, Guid employment)
    {
        var start = _h.Today.AddDays(-300);
        var structure = (Guid)(await _h.RowAsync("hrm.salary_structures", company, new Dictionary<string, object?> { ["currency_code"] = "PKR" }, Ct))["id"]!;
        var assignment = await _h.RowAsync("hrm.compensation_assignments", company, new Dictionary<string, object?>
        {
            ["employment_id"] = employment, ["structure_id"] = structure, ["valid_from"] = start, ["valid_to"] = null, ["gross_amount"] = 987654.32m, ["currency_code"] = "PKR",
        }, Ct);
        await _h.RowAsync("hrm.compensation_lines", company, new Dictionary<string, object?> { ["assignment_id"] = assignment["id"], ["amount"] = 987654.32m, ["percent"] = null, ["formula"] = null }, Ct);
        var run = (Guid)(await _h.RowAsync("hrm.pay_runs", company, new Dictionary<string, object?> { ["status"] = "calculated", ["kind"] = "regular" }, Ct))["id"]!;
        await _h.RowAsync("hrm.pay_results", company, new Dictionary<string, object?>
        {
            ["pay_run_id"] = run, ["employment_id"] = employment, ["gross"] = 987654.32m, ["deductions"] = 0m, ["net"] = 987654.32m, ["tax_year"] = Year,
        }, Ct);
        return run;
    }

    private async Task<Dictionary<string, (HttpStatusCode Status, string Body)>> ReadAsync(Guid user, Guid employment, Guid company)
    {
        var read = new Dictionary<string, (HttpStatusCode, string)>(StringComparer.Ordinal);
        foreach (var page in Pages(employment, company))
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
        await PayAsync(org.Company, someone);
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var both = await _h.UserAsync(Ct, null, "hr_admin");
        var elsewhere = await _h.CompanyAsync(Ct);
        await _h.AssignAsync(both, await _h.RoleIdAsync("payroll_officer", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(both, await _h.RoleIdAsync("payroll_manager", Ct), elsewhere, _h.Today.AddDays(-1), null, Ct);
        Assert.Empty(More(await ReadAsync(hr, someone, org.Company), await ReadAsync(both, someone, org.Company)));

        // The control: payroll of this company sees the amounts, so the pages do hold them.
        var payroll = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.AssignAsync(payroll, await _h.RoleIdAsync("payroll_officer", Ct), org.Company, _h.Today.AddDays(-1), null, Ct);
        var seen = await ReadAsync(payroll, someone, org.Company);
        Assert.Contains(Mark, seen["/api/hrm/compensation-lines?limit=200"].Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, seen[$"/api/hrm/rewards/{someone}/{Year}"].Status);
        Assert.Contains(Mark, seen[$"/api/hrm/comp/allowance-report?companyId={org.Company}"].Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)] // the shipped roles alone: every line manager is an employee, whose role reads their own pay
    [InlineData(true)] // and a role of the customer for one's own salary
    public async Task R2297_GHR_06_a_right_to_ones_own_pay_shows_a_line_manager_no_salary_of_the_team(bool ownSalary)
    {
        var org = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (manager, user) = await org.HireAsync("line_manager");
        var (member, _) = await org.HireAsync(manager: manager);
        await PayAsync(org.Company, member);
        var without = await ReadAsync(user, member, org.Company);
        await _h.AssignAsync(user, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        if (ownSalary)
        {
            await _h.AssignAsync(user, await _h.RoleAsync(Ct,
                ["hrm.pay.compensation.read", "hrm.pay.gratuity.read", "hrm.compensation_assignments.read", "hrm.compensation_lines.read", "hrm.pay_results.read", "hrm.comp.allowances.read", "hrm.comp.rewards.read", "hrm.retro_adjustments.read", "hrm.salary_holds.read"],
                [("*", "own")], [("*", "class:salary", "read_only")]), null, _h.Today.AddDays(-1), null, Ct);
        }

        Assert.Empty(More(without, await ReadAsync(user, member, org.Company)));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, $"/api/hrm/rewards/{manager}/{Year}", Ct)).Status); // their own stays
    }
}
