using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Payslips;

/// <summary>
/// A company with a locked payroll run of two employees who each have a user (slice S1.40b): a payroll officer with the payslip and report rights, and helpers that run the payslip jobs in a worker with a
/// file store and a printing browser, download a payslip's bytes and open a PDF with a password in a PDF reader. Dates are the harness clock's in Asia/Karachi.
/// </summary>
internal sealed class PayslipRig
{
    public const string Runs = PayRunRig.Runs;

    private readonly AccessHarness _h;
    private readonly TenancyFixture _fx;

    private PayslipRig(AccessHarness h, TenancyFixture fx, PaymentRig pay)
    {
        _h = h;
        _fx = fx;
        Pay = pay;
    }

    public PaymentRig Pay { get; }

    public Guid Officer { get; private set; }

    public Guid A { get; private set; }

    public Guid B { get; private set; }

    public Guid UserA { get; private set; }

    public Guid UserB { get; private set; }

    public Guid Run { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string[] OfficerRights { get; } =
    [
        "hrm.pay.payslip.read_all", "hrm.pay.payslip.generate", "hrm.pay.payslip.resend", "hrm.pay_reports.read", "hrm.pay_results.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.employments.read",
        "hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.payment_batches.create", "doc.generated_documents.create", "doc.templates.generate_salary", "doc.templates.read", "itg.exports.run",
    ];

    /// <summary>Two employees (50,000 and 40,000 basic, one bank account each) with linked users, and a payslip officer; the run is made but not locked yet.</summary>
    public static async Task<PayslipRig> CreateAsync(AccessHarness h, TenancyFixture fx, bool lockRun = true, bool thisMonth = false)
    {
        var pay = await PaymentRig.CreateAsync(h, fx, thisMonth);
        var rig = new PayslipRig(h, fx, pay);
        rig.A = await pay.EmployeeAsync(50_000m, pay.Bank_(1, "remainder"));
        rig.B = await pay.EmployeeAsync(40_000m, pay.Bank_(1, "remainder"));
        rig.UserA = await rig.LinkAsync(rig.A);
        rig.UserB = await rig.LinkAsync(rig.B);
        rig.Officer = await h.UserAsync(Ct);
        await h.AssignAsync(rig.Officer, await h.RoleAsync(Ct, OfficerRights, [("*", "all")], [("*", "class:salary", "editable")]), null, pay.Rig.Today.AddDays(-1), null, Ct);
        if (lockRun)
        {
            rig.Run = await pay.LockedRunAsync();
        }

        return rig;
    }

    public async Task<Guid> CalculatedRunAsync()
    {
        var run = await Pay.Rig.RunAsync();
        await Pay.Rig.AskAsync(run);
        await Pay.Rig.RunJobsAsync();
        return run;
    }

    public async Task LockAsync(Guid run) => Run = await Pay.LockedRunWithAsync(run);

    /// <summary>A user with the employee role linked to the employment (the portal resolves a person's employments from this link).</summary>
    public async Task<Guid> LinkAsync(Guid employment)
    {
        var user = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        return user;
    }

    /// <summary>Runs the payslip jobs of the customer in a worker that has a file store, a scanner that finds nothing and a printing browser without a sandbox.</summary>
    public async Task JobsAsync()
    {
        await using var jobs = await Pay.Rig.JobsAsync();
        await jobs.RunUntilIdleAsync(jobs.Worker(extra: s =>
        {
            DocumentTestServices.Register(s, _h.FilesRoot);
            s.RemoveAll<PdfRendererOptions>();
            s.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
        }), Ct);
        var failed = await jobs.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code in ('hrm.payslips_generate', 'hrm.payslips_email') and r.company_id = $1 and r.status not in ('succeeded', 'cancelled')", Ct, null, Pay.Rig.Company);
        Assert.True(failed == 0, await jobs.DumpAsync(Ct));
    }

    public async Task<Answer> GenerateAsync(Guid? run = null, object? body = null)
    {
        var answer = await _h.PostAsync(Officer, $"{Runs}/{run ?? Run}/payslips", body ?? new { }, Ct);
        return answer;
    }

    public async Task<Guid> SlipAsync(Guid employment) =>
        await _h.ScalarAsync<Guid>("select id from hrm.payslips where employment_id = $1 and status = 'generated'", Ct, employment);

    public async Task<byte[]> BytesAsync(Guid user, Guid slip, bool protectedCopy = false)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var response = await client.GetAsync(new Uri($"/api/hrm/payslips/{slip}/file{(protectedCopy ? "?protected=true" : string.Empty)}", UriKind.Relative), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    /// <summary>The reader of the tests: pypdf (BSD-3-Clause, test machines only; the Python is <c>ERP_TEST_PYTHON</c> when set, else <c>python3</c>) opens the PDF with the password, as any reader would; exit code 3 when it does not open.</summary>
    private const string ReaderScript = """
        import sys
        from pypdf import PdfReader
        reader = PdfReader(sys.argv[1])
        if reader.is_encrypted:
            if len(sys.argv) < 3 or reader.decrypt(sys.argv[2]) == 0:
                sys.exit(3)
        sys.stdout.buffer.write("\n".join((page.extract_text() or "") for page in reader.pages).encode("utf-8"))
        """;

    /// <summary>The text of a PDF as a reader gives it (null password for none); the exit code says whether the reader opened it (0) or not (3).</summary>
    public static async Task<(int Exit, string Text)> ReadAsync(byte[] pdf, string? password)
    {
        var file = Path.Combine(Path.GetTempPath(), "slip-" + Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(file, pdf, Ct);
        try
        {
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ERP_TEST_PYTHON") is { Length: > 0 } python ? python : "python3") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
            start.ArgumentList.Add("-P"); // no current-folder imports: only the installed reader is used
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(ReaderScript);
            start.ArgumentList.Add(file);
            if (password is not null)
            {
                start.ArgumentList.Add(password);
            }

            using var process = Process.Start(start)!;
            var text = await process.StandardOutput.ReadToEndAsync(Ct);
            var error = await process.StandardError.ReadToEndAsync(Ct);
            await process.WaitForExitAsync(Ct);
            Assert.True(process.ExitCode is 0 or 3, error);
            return (process.ExitCode, text);
        }
        finally
        {
            File.Delete(file);
        }
    }

    public static JsonElement Items(Answer a) => a.Json.GetProperty("items");
}
