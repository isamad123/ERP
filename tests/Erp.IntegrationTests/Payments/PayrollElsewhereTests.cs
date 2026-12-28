using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Payments;

/// <summary>
/// S1.84c (R-2600; FR-KRN-IAM-12, FR-XM-32, FR-HRM-PAY-11, FR-HRM-PAY-23) with the real access engine and the shipped roles: the auditor of all companies who runs the payroll of company B reads
/// the pay run of company A and does nothing to it, from the calculation to the bank file. The run then goes on in the hands of its own payroll, so every refused step was one that works.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayrollElsewhereTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] PayrollRoles = ["payroll_officer", "payroll_manager", "payroll_approver"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> AuditorWithPayrollOfAsync(Guid company)
    {
        var user = await _h.UserAsync(Ct, null, "auditor");
        foreach (var role in PayrollRoles)
        {
            await _h.AssignAsync(user, await _h.RoleIdAsync(role, Ct), company, _h.Today.AddDays(-1), null, Ct);
        }

        return user;
    }

    /// <summary>Every step is refused for the right, not for another reason.</summary>
    private async Task RefusedAsync(Guid user, params (string Path, object? Body)[] steps)
    {
        var wrong = new List<string>();
        foreach (var (path, body) in steps)
        {
            var answer = await _h.PostAsync(user, path, body, Ct);
            if (answer.Status is not (HttpStatusCode.NotFound or HttpStatusCode.Forbidden))
            {
                wrong.Add($"{path}: {(int)answer.Status} {answer.Body[..Math.Min(200, answer.Body.Length)]}");
            }
        }

        Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
    }

    [Fact]
    public async Task R2600_FR_KRN_IAM_12_FR_HRM_PAY_11_PAY_23_the_auditor_of_all_companies_who_runs_the_payroll_of_another_one_does_nothing_to_this_ones()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var paid = await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var elsewhere = await AuditorWithPayrollOfAsync(await _h.CompanyAsync(Ct));
        var here = await AuditorWithPayrollOfAsync(p.Rig.Company);
        var calculate = new { acceptOpenItems = true };

        // Making a run, and calculating it.
        var made = await _h.PostAsync(elsewhere, Runs, new { payGroupId = p.Rig.Group, payPeriodId = p.Rig.Period.Id }, Ct);
        Assert.False((int)made.Status is >= 200 and < 300, made.Body);
        Assert.Contains("group_not_found", made.Body, StringComparison.Ordinal);
        var run = await p.Rig.RunAsync();
        await RefusedAsync(elsewhere, ($"{Runs}/{run}/calculate", calculate), ($"{Runs}/{run}/cancel", new { reason = "not mine" }));
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();

        // The calculated run: readable by the auditor's right, and nothing more.
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(elsewhere, $"{Runs}/{run}/summary", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(elsewhere, $"{Runs}/{run}/results", Ct)).Status);
        await RefusedAsync(elsewhere,
            ($"{Runs}/{run}/recalculate", calculate), ($"{Runs}/{run}/validate", null), ($"{Runs}/{run}/review", new { }),
            ($"{Runs}/{run}/flags/resolve", new { action = "exclude", employmentIds = new[] { paid }, reason = "not mine" }),
            ($"{Runs}/{run}/holds", new { employmentId = paid, reason = "not mine" }),
            ("/api/hrm/pay/whatif", new { runId = run, changes = new[] { new { kind = "raise", percent = "5", validFrom = PayRunRig.Iso(p.Rig.Period.Start) } } }));
        Assert.Equal("calculated", (await p.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        await p.LockedRunWithAsync(run);

        // The locked run: no bank file, no payslips, no journal, no way back.
        await RefusedAsync(elsewhere,
            ($"{Runs}/{run}/lock", null), ($"{Runs}/{run}/payment-batches", new { companyBankAccountId = p.CompanyAccount, templateId = p.Template }), ($"{Runs}/{run}/payslips", new { }),
            ($"{Runs}/{run}/journal/export", new { format = "csv" }), ($"{Runs}/{run}/reopen", new { reason = "not mine" }), ($"{Runs}/{run}/close", null));
        var batches = await p.BatchesAsync(run);
        Assert.True(batches.Status == HttpStatusCode.OK, batches.Body);
        var batch = PaymentRig.Item(batches, "bank_transfer").GetProperty("id").GetGuid();
        var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, batch);
        var version = await _h.ScalarAsync<long>("select row_version from hrm.payment_lines where id = $1", Ct, line);
        await RefusedAsync(elsewhere,
            ($"/api/hrm/payment-batches/{batch}/validate", null), ($"/api/hrm/payment-batches/{batch}/download", new { }), ($"/api/hrm/payment-batches/{batch}/cancel", new { reason = "not mine" }),
            ($"/api/hrm/payment-lines/{line}/mark", new { status = "paid", paidOn = PayRunRig.Iso(p.Rig.Today), rowVersion = version }));
        Assert.True((await _h.GetAsync(elsewhere, $"/api/hrm/payment-lines/{line}/reveal", Ct)).Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);

        // The control: the same person with payroll of this company does it.
        var validated = await _h.PostAsync(here, $"/api/hrm/payment-batches/{batch}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        var slips = await _h.PostAsync(here, $"{Runs}/{run}/payslips", new { }, Ct);
        Assert.True(slips.Status == HttpStatusCode.Accepted, slips.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(here, $"/api/hrm/payment-lines/{line}/reveal", Ct)).Status);
    }
}
