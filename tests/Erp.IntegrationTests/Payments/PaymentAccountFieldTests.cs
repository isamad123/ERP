using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Payments;

/// <summary>
/// The account of a payment line is a copy of the employee's bank account and follows the same class (slice S1.84a, R-2281; R-614; FR-KRN-IAM-13, GHR-06): the batch page and the bank
/// advice show the shipped auditor a masked title, never the name in full; payroll sees it as before; a role that hides personal fields gets neither title nor masked number.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PaymentAccountFieldTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Title = "Salary account 1";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task R614_FR_KRN_IAM_13_S184a_the_account_paid_follows_the_class_of_the_employees_bank_account_on_the_batch_page_and_in_the_bank_advice()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var batch = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();

        async Task<(string? Title, string? Iban, string? ReportTitle, string? ReportAccount)> SeenAsync(Guid user)
        {
            var page = await _h.GetAsync(user, $"/api/hrm/payment-batches/{batch}/detail", Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            var line = page.Json.GetProperty("lines").EnumerateArray().Single();
            var report = await _h.GetAsync(user, $"/api/hrm/payroll-reports/bank_advice?runId={run}", Ct);
            Assert.True(report.Status == HttpStatusCode.OK, report.Body);
            var row = report.Json.GetProperty("rows").EnumerateArray().Single();
            return (line.GetProperty("accountTitle").GetString(), line.GetProperty("iban").GetString(), row.GetProperty("accountTitle").GetString(), row.GetProperty("account").GetString());
        }

        var payroll = await SeenAsync(await _h.UserAsync(Ct, null, "payroll_officer"));
        Assert.Equal((Title, Title), (payroll.Title, payroll.ReportTitle));
        Assert.EndsWith(payroll.Iban![^4..], payroll.ReportAccount!, StringComparison.Ordinal);

        // The shipped auditor: masked as in hrm.employee_bank_accounts; the number was always masked and stays.
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var masked = await SeenAsync(auditor);
        Assert.Equal(("****nt 1", "****nt 1"), (masked.Title, masked.ReportTitle));
        Assert.Equal((payroll.Iban, payroll.ReportAccount), (masked.Iban, masked.ReportAccount));
        var generated = await _h.GetAsync(auditor, $"/api/hrm/payment-lines?batchId={batch}&limit=10", Ct);
        Assert.True(generated.Status == HttpStatusCode.OK, generated.Body);
        Assert.DoesNotContain(Title, generated.Body, StringComparison.Ordinal);

        // A customer's role that hides personal fields.
        var closed = await _h.UserAsync(Ct);
        await _h.AssignAsync(closed, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay_reports.read", "hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")],
            [("*", "class:salary", "read_only"), ("*", "class:personal", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal((null, null, null, null), await SeenAsync(closed));

        // The change log says that a line was made, without the name (no person's key could protect it, R-21).
        var log = await _h.ScalarAsync<string>("select changes::text from aud.change_log where entity_type = 'hrm.payment_lines' and action = 'create' and entity_id = (select id from hrm.payment_lines where batch_id = $1)", Ct, batch);
        Assert.Contains("account_title", log, StringComparison.Ordinal);
        Assert.DoesNotContain(Title, log, StringComparison.Ordinal);
    }
}
