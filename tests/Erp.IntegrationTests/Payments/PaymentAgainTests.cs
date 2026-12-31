using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Npgsql;

namespace Erp.IntegrationTests.Payments;

/// <summary>
/// Gap part G23 (CR-251, lines B91 to B94; FR-HRM-PAY-23, FR-HRM-PAY-25, FR-XM-05, FR-XM-06, FR-XM-32) through the real API and a real PostgreSQL: the shipped example layout for people with an IBAN
/// only, a refused payment that waits while the cash list is paid, paying again only to a corrected account or with a reason, a cancelled repayment, and payments confirmed without a file of the bank by
/// a second person. Its own customer, because who else holds a right in the company matters here.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-HRM-PAY-25")]
public sealed partial class PaymentAgainTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Api = "/api/hrm/payment-batches/";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "pag");
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ B91

    [Fact]
    public async Task G23_B91_FR_HRM_PAY_23_the_shipped_example_file_takes_people_with_an_iban_only_with_a_number_only_and_with_both()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var iban = PaymentRig.NewIban();
        var both = PaymentRig.NewIban();
        object Account(string? i, string? n) => new { action = "add", paymentMode = "bank_transfer", bankId = p.Bank, accountTitle = "Salary account", iban = i, accountNumber = n, splitKind = "remainder", priority = 1, validFrom = PayRunRig.Iso(p.Rig.Period.Start.AddDays(-400)) };
        var one = await NoAsync(await p.EmployeeAsync(50_000m, Account(iban, null)));
        var two = await NoAsync(await p.EmployeeAsync(40_000m, Account(null, "0102030405")));
        var three = await NoAsync(await p.EmployeeAsync(30_000m, Account(both, "0908070605")));
        var run = await p.LockedRunAsync();
        var example = await _h.ScalarAsync<Guid>("select id from doc.templates where code = 'bank_file_example_csv' and company_id is null", Ct);
        var batch = PaymentRig.Item(await p.BatchesAsync(run, new { companyBankAccountId = p.CompanyAccount, templateId = example }), "bank_transfer").GetProperty("id").GetGuid();

        var checks = await _h.PostAsync(p.Officer, Api + batch + "/validate", null, Ct);
        Assert.True(checks.Json.GetProperty("passed").GetBoolean(), checks.Body);
        var made = await _h.PostAsync(p.Officer, Api + batch + "/download", null, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var rows = (await p.FileAsync(made.Json.GetProperty("fileId").GetGuid())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("reference,employee_no,account_title,iban,account_number,amount,currency", rows[0]); // the columns the example always had
        Assert.Contains(rows, r => r.Contains($",{one},Salary account,{iban},,50000.00,", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Contains($",{two},Salary account,,0102030405,40000.00,", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Contains($",{three},Salary account,{both},0908070605,30000.00,", StringComparison.Ordinal));

        // A layout that asks for both by name is as strict as it was.
        var strict = await PaymentRig.CreateAsync(_h, fx);
        await strict.EmployeeAsync(50_000m, strict.Bank_(1, "remainder"));
        var both2 = await strict.TemplateAsync("both_" + Guid.NewGuid().ToString("N")[..6], "csv", "{{ for line in lines }}{{ line.iban }},{{ line.account_number }}\n{{ end }}");
        var second = PaymentRig.Item(await strict.BatchesAsync(await strict.LockedRunAsync(), new { companyBankAccountId = strict.CompanyAccount, templateId = both2 }), "bank_transfer").GetProperty("id").GetGuid();
        Assert.Contains("account_missing", (await _h.PostAsync(strict.Officer, Api + second + "/validate", null, Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G23_B91_an_earlier_customer_gets_the_repaired_example_once_and_a_layout_a_customer_changed_is_left_alone()
    {
        const string Now = "select v.version || '|' || v.status || '|' || (v.body like '%iban_if_any%') || '|' || (select count(*) from doc.template_versions x where x.template_id = t.id and x.status = 'active') from doc.templates t join doc.template_versions v on v.id = t.active_version_id where t.code = 'bank_file_example_csv' and t.company_id is null";
        const string Before = "reference,employee_no,account_title,iban,account_number,amount,currency\n{{ for line in lines }}{{ line.reference }},{{ line.employee_no }},{{ line.account_title }},{{ line.iban }},{{ line.account_number }},{{ line.amount | math.format \"0.00\" }},{{ batch.currency }}\n{{ end }}";
        var folders = new[] { Path.Combine(Root(), "src/Modules/Hrm/Erp.Hrm.Infrastructure/Access") };
        await using var owner = await _h.OwnerAsync(null, Ct);
        await using var tx = await owner.BeginTransactionAsync(Ct); // rolled back: the other tests of this customer keep the example
        async Task<string> StateAsync()
        {
            await using var command = new NpgsqlCommand(Now, owner, tx);
            return (string)(await command.ExecuteScalarAsync(Ct))!;
        }

        async Task BodyAsync(string body, Guid by)
        {
            await using var command = new NpgsqlCommand("update doc.template_versions set body = $1, created_by = $2 where id = (select active_version_id from doc.templates where code = 'bank_file_example_csv' and company_id is null)", owner, tx) { Parameters = { new() { Value = body }, new() { Value = by } } };
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
        }

        Assert.Equal("1|active|true|1", await StateAsync());
        await BodyAsync(Before, BaselineSeed.SystemUserId);
        await TemplateSeedSetup.EnsureAsync(owner, tx, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal("2|active|true|1", await StateAsync());
        await TemplateSeedSetup.EnsureAsync(owner, tx, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal("2|active|true|1", await StateAsync());

        // The same text written by a person, and a text of their own: theirs.
        await BodyAsync(Before, Guid.CreateVersion7());
        await TemplateSeedSetup.EnsureAsync(owner, tx, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal("2|active|false|1", await StateAsync());
        await BodyAsync("own layout {{ batch.number }}", Guid.CreateVersion7());
        await TemplateSeedSetup.EnsureAsync(owner, tx, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal("2|active|false|1", await StateAsync());
        await tx.RollbackAsync(Ct);
    }

    // ------------------------------------------------------------------ B92

    [Fact]
    public async Task G23_B92_the_cash_and_cheque_lists_are_checked_and_paid_while_a_refused_bank_payment_waits_and_the_run_is_paid_only_with_the_last_one()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var (_, corrected) = await BankedAsync(p, 50_000m);
        await p.EmployeeAsync(45_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        var bank = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        await ReplyAsync(p, bank, (1, "failed"), (2, "paid"));

        foreach (var mode in new[] { "cheque", "cash" })
        {
            var batch = PaymentRig.Item(made, mode).GetProperty("id").GetGuid();
            var checks = await _h.PostAsync(p.Officer, Api + batch + "/validate", null, Ct);
            Assert.True(checks.Json.GetProperty("passed").GetBoolean(), checks.Body); // "the total does not match" before
            var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, batch);
            var paid = await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct);
            Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);
            Assert.False(paid.Json.GetProperty("runPaid").GetBoolean(), paid.Body); // one payment is still owed
        }

        var coverage = await _h.GetAsync(p.Officer, $"/api/hrm/pay-runs/{run}/payment-coverage", Ct);
        Assert.Equal(1, coverage.Json.GetProperty("failed").GetInt32());
        Assert.False(coverage.Json.GetProperty("covered").GetBoolean());

        await corrected();
        var again = await ReissueAsync(p, bank, new { });
        await DownloadAsync(p, again);
        Assert.True((await ReplyAsync(p, again, (1, "paid"))).GetProperty("runPaid").GetBoolean());
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
    }

    // ------------------------------------------------------------------ B93

    [Fact]
    public async Task G23_B93_a_refused_payment_goes_to_the_same_account_again_only_with_a_reason_and_the_corrected_ones_can_go_first()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var (first, corrected) = await BankedAsync(p, 50_000m);
        var (second, _) = await BankedAsync(p, 40_000m);
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        await ReplyAsync(p, bank, (1, "failed"), (2, "failed"));

        // Both still have the account the bank refused: the list says so, and nothing is sent.
        Assert.Equal(["same", "same"], await StatesAsync(p, run));
        var refused = await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("errors.hrm.payment.same_account", refused.Body, StringComparison.Ordinal);
        Assert.Equal((2, 0), (refused.Json.GetProperty("count").GetInt32(), refused.Json.GetProperty("others").GetInt32()));
        Assert.Equal([await NoAsync(first), await NoAsync(second)], refused.Json.GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("employeeNo").GetString()!));
        Assert.DoesNotContain("PK", refused.Body, StringComparison.Ordinal); // never an account
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { onlyCorrected = true }, Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where pay_run_id = $1", Ct, run));

        // One is corrected: it goes first, the other goes on waiting.
        await corrected();
        Assert.Equal(["corrected", "same"], await StatesAsync(p, run));
        var queue = await _h.GetAsync(p.Officer, "/api/hrm/payment-failed-queue?runId=" + run, Ct);
        WebAnswers.Same("payment-failed", queue.Json, "account", "accountCorrected", "mode");
        refused = await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { }, Ct);
        Assert.Equal((1, 1), (refused.Json.GetProperty("count").GetInt32(), refused.Json.GetProperty("others").GetInt32()));
        WebAnswers.Same("payment-same-account", refused.Json, "key", "status", "type", "title");
        var one = await ReissueAsync(p, bank, new { onlyCorrected = true });
        Assert.Equal(first, await _h.ScalarAsync<Guid>("select r.employment_id from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where l.batch_id = $1", Ct, one));
        Assert.Equal(["same"], await StatesAsync(p, run));

        // The account is right after all (the bank had closed it by mistake): with the reason, kept in the security log as an override.
        var two = await ReissueAsync(p, bank, new { sameAccountReason = "The bank confirmed by phone that the account is open again" });
        Assert.Equal(second, await _h.ScalarAsync<Guid>("select r.employment_id from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where l.batch_id = $1", Ct, two));
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.payment_batch.same_account' and details -> 'payload' ->> 'kind' = 'override' and details -> 'payload' ->> 'reason' like 'The bank confirmed%'
              and details::text like '%' || $1 || '%'
            """, Ct, run.ToString()));
        Assert.Empty(await StatesAsync(p, run));
        Assert.Contains("nothing_failed", (await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { sameAccountReason = "again" }, Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G23_B93_FR_XM_05_a_cancelled_repayment_is_owed_again_and_paid_once()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var (employee, corrected) = await BankedAsync(p, 50_000m);
        await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        var bank = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        await ReplyAsync(p, bank, (1, "failed"));
        var mistaken = await ReissueAsync(p, bank, new { sameAccountReason = "sent too early" });

        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(p.Officer, Api + mistaken + "/cancel", new { reason = " " }, Ct)).Status);
        var cancelled = await _h.PostAsync(p.Officer, Api + mistaken + "/cancel", new { reason = "wrong account" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal(mistaken, cancelled.Json.GetProperty("cancelled").EnumerateArray().Single().GetProperty("id").GetGuid()); // only this one: the run's other lists stay
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where pay_run_id = $1 and batch_kind = 'regular' and status = 'cancelled'", Ct, run));

        // Owed again: counted with the run (the cash list passes), in the list with the bank's reason, compared with the account the bank refused, and paid again from the cancelled batch.
        Assert.True((await _h.PostAsync(p.Officer, Api + PaymentRig.Item(made, "cash").GetProperty("id").GetGuid() + "/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var item = (await _h.GetAsync(p.Officer, "/api/hrm/payment-failed-queue?runId=" + run, Ct)).Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal((mistaken, "same", "Account closed"), (item.GetProperty("batchId").GetGuid(), item.GetProperty("account").GetString(), item.GetProperty("reason").GetString()));
        Assert.Equal(1, (await _h.GetAsync(p.Officer, Api + mistaken + "/detail", Ct)).Json.GetProperty("payAgain").GetInt32());
        Assert.Equal(0, (await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct)).Json.GetProperty("payAgain").GetInt32());
        Assert.Contains("nothing_failed", (await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { sameAccountReason = "x" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("same_account", (await _h.PostAsync(p.Officer, Api + mistaken + "/reissue", new { }, Ct)).Body, StringComparison.Ordinal);

        // Two people press "pay again" at the same moment: one new payment.
        await corrected();
        var twice = await Task.WhenAll(_h.PostAsync(p.Officer, Api + mistaken + "/reissue", new { }, Ct), _h.PostAsync(p.Officer, Api + mistaken + "/reissue", new { }, Ct));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], twice.Select(a => a.Status).Order());
        var last = twice.Single(a => a.Status == HttpStatusCode.OK).Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
        Assert.Equal(await p.NetAsync(run, employee), await _h.ScalarAsync<decimal>("""
            select sum(l.amount) from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where r.employment_id = $1 and l.status not in ('failed', 'reissued') and l.batch_status <> 'cancelled'
            """, Ct, employee));
        Assert.Empty(await StatesAsync(p, run));

        // Once the file has left, it is not cancelled any more.
        await DownloadAsync(p, last);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, Api + last + "/cancel", new { reason = "too late" }, Ct)).Status);
    }

    // ------------------------------------------------------------------ B94

    [Fact]
    public async Task G23_B94_FR_XM_32_a_second_person_confirms_the_payments_of_a_bank_batch_without_a_file_and_the_run_is_paid()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(30_000m, p.Bank_(1, "remainder"));
        var other = await ColleagueAsync(p);
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        var today = PayRunRig.Iso(p.Rig.Today);
        object Body(object? valueDate = null, string? reference = "Statement 2027/14", string? reason = "The bank sends no file; seen on the statement", int[]? exceptLineNos = null) => new { valueDate = valueDate ?? today, reference, reason, exceptLineNos };

        // Not before the file has left: it could still be sent afterwards.
        Assert.Contains("not_confirmable", (await _h.PostAsync(other, Api + bank + "/confirm", Body(), Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(other, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").ValueKind);
        await DownloadAsync(p, bank);

        // The maker is told that somebody else has to; nothing changes, and somebody without the right does nothing.
        Assert.Equal("somebody_else", (await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").GetProperty("answer").GetString());
        var own = await _h.PostAsync(p.Officer, Api + bank + "/confirm", Body(), Ct);
        Assert.Equal(HttpStatusCode.Conflict, own.Status);
        Assert.Contains("confirmed_by_maker", own.Body, StringComparison.Ordinal);
        var linked = await _h.OnePersonAsync(p.Officer, other, Ct); // R-3958: another account of the maker is the maker
        Assert.Contains("confirmed_by_maker", (await _h.PostAsync(other, Api + bank + "/confirm", Body(), Ct)).Body, StringComparison.Ordinal);
        await _h.UnlinkAsync(linked, Ct);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read"], [("*", "all")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, Api + bank + "/confirm", Body(), Ct)).Status);

        // Date, reference and reason are asked for, and the date fits.
        foreach (var (body, field) in new[]
        {
            (Body(PayRunRig.Iso(p.Rig.Today.AddDays(1))), "valueDate"), (Body(PayRunRig.Iso(p.Rig.Today.AddDays(-1))), "valueDate"), (Body(reference: " "), "reference"), (Body(reason: null), "reason"),
            (Body(exceptLineNos: [9]), "exceptLineNos"),
        })
        {
            var wrong = await _h.PostAsync(other, Api + bank + "/confirm", body, Ct);
            Assert.True(wrong.Status == HttpStatusCode.BadRequest && wrong.Body.Contains(field, StringComparison.Ordinal), wrong.Body);
        }

        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where batch_id = $1 and status = 'pending'", Ct, bank));

        // Two of the three were seen on the statement; the third goes on waiting.
        Assert.Equal("yes", (await _h.GetAsync(other, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").GetProperty("answer").GetString());
        var part = await _h.PostAsync(other, Api + bank + "/confirm", Body(exceptLineNos: [3]), Ct);
        Assert.True(part.Status == HttpStatusCode.OK, part.Body);
        Assert.Equal((2, 1, false, "partially_paid", false), (part.Json.GetProperty("paid").GetInt32(), part.Json.GetProperty("waiting").GetInt32(), part.Json.GetProperty("alone").GetBoolean(),
            part.Json.GetProperty("batchStatus").GetString(), part.Json.GetProperty("runPaid").GetBoolean()));
        var detail = await _h.GetAsync(other, Api + bank + "/detail", Ct);
        WebAnswers.Same("payment-batch", detail.Json, "status", "mode", "kind", "answer", "alone", "waiting", "payAgain");

        // Two answers at once for the last one: one counts.
        var twice = await Task.WhenAll(_h.PostAsync(other, Api + bank + "/confirm", Body(), Ct), _h.PostAsync(other, Api + bank + "/confirm", Body(), Ct));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], twice.Select(a => a.Status).Order());
        Assert.True(twice.Single(a => a.Status == HttpStatusCode.OK).Json.GetProperty("runPaid").GetBoolean());
        Assert.Equal("paid|paid", await _h.ScalarAsync<string>("select r.status || '|' || b.status from hrm.pay_runs r join hrm.payment_batches b on b.pay_run_id = r.id where r.id = $1", Ct, run));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where batch_id = $1 and status = 'paid' and status_by = $2 and bank_reference = 'Statement 2027/14' and value_date = $3", Ct, bank, other, p.Rig.Today));

        // Kept: with the batch (never changed again), in the change log and in the security log, not as an override.
        Assert.Equal($"2|{other}|2|1", await _h.ScalarAsync<string>("select jsonb_array_length(confirmations) || '|' || (confirmations -> 0 ->> 'by') || '|' || (confirmations -> 0 ->> 'lines') || '|' || (confirmations -> 1 ->> 'lines') from hrm.payment_batches where id = $1", Ct, bank));
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'hrm.payment_batch.confirmed' and details -> 'payload' ->> 'kind' = 'confirmation' and details -> 'payload' ->> 'reason' like 'The bank sends%' and actor = $1", Ct, other.ToString()));
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.payment_batches' and entity_id = $1 and actor_user_id = $2", Ct, bank, other) >= 2);

        // Paid for good: a reply that says otherwise changes nothing (FR-XM-05).
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(other, Api + bank + "/status-import", new { content = "reference,status\nX,failed\n" }, Ct)).Status);
    }

    [Fact]
    public async Task G23_B94_FR_XM_32_where_nobody_else_can_the_maker_confirms_alone_and_it_stands_in_the_security_log()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        var body = new { valueDate = PayRunRig.Iso(p.Rig.Today), reference = "Statement 3", reason = "small company, one payroll person" };

        // Nobody else holds the right for this company any more: a colleague of another company does not count, nor one whose account is closed or whose role has ended.
        await _h.ExecAsync("""
            update iam.users set status = 'disabled' where id <> $1 and not is_system and exists (
                select 1 from iam.user_roles ur join iam.role_permissions rp on rp.role_id = ur.role_id join iam.permissions pe on pe.id = rp.permission_id where ur.user_id = iam.users.id and pe.code = 'hrm.pay.payment_status.import')
            """, Ct, p.Officer);
        var elsewhere = (await PaymentRig.CreateAsync(_h, fx)).Rig.Company;
        await _h.ExecAsync("update iam.users set status = 'disabled' where id <> $1 and not is_system and username like 'acc%' and exists (select 1 from iam.user_roles ur join iam.role_permissions rp on rp.role_id = ur.role_id join iam.permissions pe on pe.id = rp.permission_id where ur.user_id = iam.users.id and pe.code = 'hrm.pay.payment_status.import')", Ct, p.Officer);
        var role = await _h.RoleAsync(Ct, ["hrm.pay.payment_status.import"], [("*", "all")]);
        await _h.AssignAsync(await _h.UserAsync(Ct), role, elsewhere, p.Rig.Today.AddDays(-9), null, Ct);
        await _h.AssignAsync(await _h.UserAsync(Ct), role, p.Rig.Company, p.Rig.Today.AddDays(-9), p.Rig.Today.AddDays(-1), Ct);
        Assert.Equal("alone", (await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").GetProperty("answer").GetString());

        // The database asks for the mark whoever writes (FR-XM-32), and never lets an entry go.
        var entry = $$"""[{"at":"2027-01-01T00:00:00Z","by":"{{p.Officer}}","valueDate":"2027-01-01","reference":"x","reason":"x","lines":1,"alone":false}]""";
        await RefusedAsync("update hrm.payment_batches set confirmations = $2::jsonb where id = $1", bank, entry);
        await RefusedAsync("update hrm.payment_batches set confirmations = $2::jsonb where id = $1", bank, entry.Replace("\"reason\":\"x\"", "\"reason\":\" \"", StringComparison.Ordinal).Replace("false", "true", StringComparison.Ordinal));

        // A member of a group with the role counts as a second person.
        var member = await _h.UserAsync(Ct);
        var group = Guid.CreateVersion7();
        await _h.ExecAsync("insert into iam.user_groups (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, '{\"en\":\"Payroll\"}', now(), $3, now(), $3)", Ct, group, "g" + Guid.NewGuid().ToString("N")[..8], BaselineSeed.SystemUserId);
        await _h.ExecAsync("insert into iam.user_group_roles (id, group_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, 'test', $5, now(), $6, now(), $6)", Ct, Guid.CreateVersion7(), group, role, p.Rig.Company, p.Rig.Today.AddDays(-1), BaselineSeed.SystemUserId);
        await _h.ExecAsync("insert into iam.user_group_members (group_id, user_id) values ($1, $2)", Ct, group, member);
        Assert.Contains("confirmed_by_maker", (await _h.PostAsync(p.Officer, Api + bank + "/confirm", body, Ct)).Body, StringComparison.Ordinal);
        await _h.ExecAsync("delete from iam.user_group_members where group_id = $1", Ct, group);

        var done = await _h.PostAsync(p.Officer, Api + bank + "/confirm", body, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.True(done.Json.GetProperty("alone").GetBoolean() && done.Json.GetProperty("runPaid").GetBoolean(), done.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'hrm.payment_batch.confirmed' and details -> 'payload' ->> 'kind' = 'override' and actor = $1", Ct, p.Officer.ToString()));
        Assert.Equal("true", await _h.ScalarAsync<string>("select confirmations -> 0 ->> 'alone' from hrm.payment_batches where id = $1", Ct, bank));

        async Task RefusedAsync(string sql, params object?[] values)
        {
            await using var owner = await _h.OwnerAsync(null, Ct);
            var e = await Assert.ThrowsAsync<PostgresException>(async () => await AccessHarness.ExecAsync(owner, sql, Ct, values));
            Assert.Equal("ck_payment_batch_confirmations", e.ConstraintName);
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>An employee paid to one bank account, and the correction HR makes of it: another account from today on.</summary>
    private async Task<(Guid Employment, Func<Task> Correct)> BankedAsync(PaymentRig p, decimal basic)
    {
        var employment = await p.EmployeeAsync(basic, p.Bank_(1, "remainder"));
        return (employment, async () =>
        {
            var row = (await _h.ScalarAsync<string>("select id || '|' || row_version from hrm.employee_bank_accounts where employment_id = $1 and valid_to is null", Ct, employment)).Split('|');
            var changed = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts",
                new { changes = new[] { new { action = "change", id = row[0], rowVersion = long.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture), effectiveFrom = PayRunRig.Iso(p.Rig.Today), iban = PaymentRig.NewIban() } }, reason = "corrected", duplicates = "review" }, Ct);
            Assert.True(changed.Status is HttpStatusCode.OK or HttpStatusCode.Created, changed.Body);
        });
    }

    private async Task<string> NoAsync(Guid employment) => await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);

    /// <summary>A second payroll person with the payment officer's rights.</summary>
    private async Task<Guid> ColleagueAsync(PaymentRig p)
    {
        var user = await _h.UserAsync(Ct);
        var role = await _h.ScalarAsync<Guid>("select role_id from iam.user_roles where user_id = $1", Ct, p.Officer);
        await _h.AssignAsync(user, role, p.Rig.Company, p.Rig.Today.AddDays(-1), null, Ct);
        return user;
    }

    private async Task DownloadAsync(PaymentRig p, Guid batch)
    {
        var answer = await _h.PostAsync(p.Officer, Api + batch + "/download", null, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
    }

    private async Task<JsonElement> ReplyAsync(PaymentRig p, Guid batch, params (int Line, string Status)[] rows)
    {
        var references = await _h.ScalarAsync<string[]>("select array_agg(payment_reference order by line_no) from hrm.payment_lines where batch_id = $1", Ct, batch);
        var answer = await _h.PostAsync(p.Colleague, Api + batch + "/status-import",
            new { content = "reference,status,bank_reference,reason,date\n" + string.Concat(rows.Select(r => $"{references[r.Line - 1]},{r.Status},,{(r.Status == "failed" ? "Account closed" : string.Empty)},\n")) }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    private async Task<Guid> ReissueAsync(PaymentRig p, Guid batch, object body)
    {
        var answer = await _h.PostAsync(p.Officer, Api + batch + "/reissue", body, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private async Task<string[]> StatesAsync(PaymentRig p, Guid run) =>
        [.. (await _h.GetAsync(p.Officer, "/api/hrm/payment-failed-queue?runId=" + run, Ct)).Json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("account").GetString()!)];

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Erp.sln")))
        {
            dir = dir.Parent;
        }

        return dir!.FullName;
    }
}
