using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Payments;

/// <summary>
/// A company with a locked payroll run and the payment set-up of slice S1.40a: a bank, a company bank account, a TEST bank file layout (fixed width; invented for these tests only, it is
/// not any bank's format, R-177), employees with the different payment instructions (60/40 split, an amount split, a single account, cheque and cash), and a payment officer with the
/// payment permissions (and the salary right the bank file template needs). Dates are the harness clock's in Asia/Karachi.
/// </summary>
internal sealed class PaymentRig
{
    public const string Runs = PayRunRig.Runs;

    /// <summary>The test layout: a header (batch number and total in minor units), one detail per line, a trailer with the count. Invented; fixed width.</summary>
    public const string TestLayout = "H{{ batch.number | string.pad_right 20 }}{{ batch.total_minor | math.format \"000000000000\" }}\n"
        + "{{ for line in lines }}D{{ line.reference | string.pad_right 28 }}{{ line.iban | string.pad_right 24 }}{{ line.amount_minor | math.format \"000000000000\" }}\n{{ end }}"
        + "T{{ batch.count | math.format \"000000\" }}\n";

    private readonly AccessHarness _h;
    private bool _live;

    private PaymentRig(AccessHarness h, PayRunRig rig)
    {
        _h = h;
        Rig = rig;
    }

    public PayRunRig Rig { get; }

    public Guid Bank { get; private set; }

    public Guid CompanyAccount { get; private set; }

    public Guid Template { get; private set; }

    public Guid Officer { get; private set; }

    /// <summary>A second payroll person with the officer's rights: whoever made a batch does not answer for its payments while there is one (FR-XM-32).</summary>
    public Guid Colleague { get; private set; }

    public Guid Structure { get; private set; }

    public (Guid Id, string Code) Basic { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<PaymentRig> CreateAsync(AccessHarness h, TenancyFixture fx, bool thisMonth = false)
    {
        var rig = await PayRunRig.CreateAsync(h, fx, lanes: 1, thisMonth: thisMonth);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var pay = new PaymentRig(h, rig);
        var from = rig.Period.Start.AddDays(-400);
        pay.Basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        pay.Structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (pay.Basic.Id, 1, null, null));
        var code = "PB" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        await using (var owner = await h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, $2, '{"en":"Test Bank"}', 'PK', now(), $3, now(), $3)
                """, Ct, Guid.CreateVersion7(), code, BaselineSeed.SystemUserId);
            pay.Bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = $1", Ct, code);
        }

        var currency = await h.ScalarAsync<string>("select base_currency_code::text from org.companies where id = $1", Ct, rig.Company);
        pay.CompanyAccount = Guid.CreateVersion7();
        await h.ExecAsync("""
            insert into org.company_bank_accounts (id, company_id, bank_code, account_title, account_number, currency_code, salary_file_format, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, 'Company salary account', '\x00'::bytea, $4, null, now(), $5, now(), $5, 1)
            """, Ct, pay.CompanyAccount, rig.Company, code, currency, BaselineSeed.SystemUserId);
        pay.Template = await pay.TemplateAsync("test_layout_" + code.ToLowerInvariant(), "fixed_width", TestLayout);
        pay.Officer = await h.UserAsync(Ct);
        string[] rights =
        [
            "hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.payment_batches.create", "hrm.pay.bankfile.download", "hrm.pay.payment_status.import", "hrm.payment_lines.reissue",
            "hrm.payment_lines.reveal", "hrm.pay_runs.read", "hrm.pay.results.read", "hrm.employments.read", "doc.generated_documents.create", "doc.templates.generate_salary", "doc.templates.read",
        ];
        var role = await h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "editable")]);
        await h.AssignAsync(pay.Officer, role, null, rig.Today.AddDays(-1), null, Ct);
        pay.Colleague = await h.UserAsync(Ct);
        await h.AssignAsync(pay.Colleague, role, null, rig.Today.AddDays(-1), null, Ct);
        return pay;
    }

    /// <summary>A bank file template of the company's own, active at once (what the template service leaves after create and activate).</summary>
    public async Task<Guid> TemplateAsync(string code, string format, string body)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"Test layout"}', 'bank_file', 'hrm.payment_batches', $3, 'en', 'tenant', null, true, now(), $4, now(), $4, 1)
            """, Ct, id, code, Rig.Company, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, $4, 'active', now(), $5, now(), $5, 1)
            """, Ct, version, id, body, format, BaselineSeed.SystemUserId);
        await _h.ExecAsync("update doc.templates set active_version_id = $2 where id = $1", Ct, id, version);
        return id;
    }

    public static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }

    /// <summary>An employee with a basic salary and the given payment accounts (changes of the bank account service).</summary>
    public async Task<Guid> EmployeeAsync(decimal basic, params object[] accounts)
    {
        var start = Rig.Period.Start.AddDays(-400);
        var employment = await Rig.HireAsync(start);
        await Rig.PayAsync(employment, Structure, Rig.Period.Start.AddDays(-120), (Basic.Id, basic));
        var added = await _h.PostAsync(Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = accounts, reason = "payment accounts", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    public object Bank_(int priority, string kind, decimal? value = null) => new
    {
        action = "add", paymentMode = "bank_transfer", bankId = Bank, accountTitle = "Salary account " + priority, iban = NewIban(), splitKind = kind, splitValue = value, priority,
        validFrom = PayRunRig.Iso(Rig.Period.Start.AddDays(-400)),
    };

    public object Offline(string mode) => new { action = "add", paymentMode = mode, splitKind = "remainder", priority = 1, validFrom = PayRunRig.Iso(Rig.Period.Start.AddDays(-400)) };

    /// <summary>Calculates, approves and locks the run of the period (the company goes live for payroll first).</summary>
    public async Task<Guid> LockedRunAsync()
    {
        var run = await Rig.RunAsync();
        await Rig.AskAsync(run);
        await Rig.RunJobsAsync();
        return await LockedRunWithAsync(run);
    }

    /// <summary>Validates, approves (by a payroll approver who prepared nothing) and locks a calculated run.</summary>
    public async Task<Guid> LockedRunWithAsync(Guid run)
    {
        Assert.Equal("calculated", (await Rig.SummaryAsync(run)).GetProperty("status").GetString());
        var validated = await _h.PostAsync(Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        if (!_live) // a company goes live once; S1.82a locks an early salary run and the month's regular run
        {
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = Rig.Company, overrideReason = "test company, not fully set up" }, Ct)).Status);
            _live = true;
        }

        var locked = await _h.PostAsync(Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        return run;
    }

    public async Task<decimal> NetAsync(Guid run, Guid employment) =>
        await _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    public async Task<Answer> BatchesAsync(Guid run, object? body = null) =>
        await _h.PostAsync(Officer, $"{Runs}/{run}/payment-batches", body ?? new { companyBankAccountId = CompanyAccount, templateId = Template }, Ct);

    public async Task<string> FileAsync(Guid fileId)
    {
        var content = await _h.GetAsync(Officer, $"/api/doc/attachments/{fileId}/content", Ct);
        Assert.Equal(HttpStatusCode.OK, content.Status);
        return content.Body;
    }

    /// <summary>The live batches of the run as the list endpoint answers them (same shape as the creation answer).</summary>
    public async Task<Answer> BatchesAsyncList(Guid run) => await _h.GetAsync(Officer, $"/api/hrm/payment-batch-views?runId={run}&status=generated", Ct);

    public static JsonElement Item(Answer a, string mode) => a.Json.GetProperty("items").EnumerateArray().First(i => i.GetProperty("mode").GetString() == mode);
}
