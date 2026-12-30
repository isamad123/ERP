using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Web;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Npgsql;

namespace Erp.IntegrationTests.Payments;

/// <summary>The points of the review of G23 (R-3795 to R-3803), each on the real API and a real PostgreSQL.</summary>
public sealed partial class PaymentAgainTests
{
    private static string Day(PaymentRig p) => PayRunRig.Iso(p.Rig.Period.Start.AddDays(-400));

    private static object Account(PaymentRig p, string title, string? iban, string? number, string kind = "remainder", decimal? value = null, int priority = 1) =>
        new { action = "add", paymentMode = "bank_transfer", bankId = p.Bank, accountTitle = title, iban, accountNumber = number, splitKind = kind, splitValue = value, priority, validFrom = Day(p) };

    private async Task<string[]> FindingsAsync(PaymentRig p, Guid batch) =>
        [.. (await _h.PostAsync(p.Officer, Api + batch + "/validate", null, Ct)).Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("blocking").GetBoolean()).Select(i => $"{i.GetProperty("code").GetString()}:{i.GetProperty("lineNo")}")];

    [Fact]
    public async Task G23_R_3795_review()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);

        // Where it is entered.
        var first = await p.EmployeeAsync(50_000m, Account(p, "Khan, Ali \"Junior\"", PaymentRig.NewIban(), null));
        foreach (var bad in new[] { "Ali\nKhan", "Ali\tKhan", "Ali\u2029Khan" })
        {
            var refused = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/employments/{first}/bank-accounts", new { changes = new[] { Account(p, bad, PaymentRig.NewIban(), null) }, reason = "x", duplicates = "review" }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Contains("errors.hrm.bank_account.title_text", refused.Body, StringComparison.Ordinal);
        }

        // What stands in the accounts from before is stopped at the check, whatever the layout; a value the layout itself takes care of is not.
        var second = await p.EmployeeAsync(40_000m, Account(p, "Sana O'Neil (Pvt.) - 2", PaymentRig.NewIban(), null));
        var planted = await p.EmployeeAsync(30_000m, Account(p, "Bilal", PaymentRig.NewIban(), null));
        const string Title = "Bilal\nPR-9,E-9,X,PK00,1,999999.00,PKR";
        await _h.ExecAsync("update hrm.employee_bank_accounts set account_title = $2 where employment_id = $1", Ct, planted, Title);
        var (firstNo, secondNo) = (await NoAsync(first), await NoAsync(second));
        var run = await p.LockedRunAsync();
        var example = await _h.ScalarAsync<Guid>("select id from doc.templates where code = 'bank_file_example_csv' and company_id is null", Ct);
        async Task<Guid> BatchAsync(Guid template)
        {
            await _h.ExecAsync("update hrm.payment_lines set batch_status = 'cancelled' where source_run_id = $1 and batch_status <> 'cancelled'", Ct, run);
            await _h.ExecAsync("update hrm.payment_batches set status = 'cancelled' where pay_run_id = $1 and status <> 'cancelled'", Ct, run);
            return PaymentRig.Item(await p.BatchesAsync(run, new { companyBankAccountId = p.CompanyAccount, templateId = template }), "bank_transfer").GetProperty("id").GetGuid();
        }

        var batch = await BatchAsync(example);
        Assert.Equal(["text_unfit:3"], await FindingsAsync(p, batch));
        var file = await _h.PostAsync(p.Officer, Api + batch + "/download", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, file.Status);
        Assert.Contains("not_validated", file.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Bilal", file.Body, StringComparison.Ordinal); // a finding names a line, never what stands in it

        // Without the line break the example takes them all: its titles are written as one field each.
        await _h.ExecAsync("update hrm.employee_bank_accounts set account_title = 'Bilal, 2' where employment_id = $1", Ct, planted);
        var plain = await p.TemplateAsync("plain_" + Guid.NewGuid().ToString("N")[..6], "csv", "{{ for line in lines }}{{ line.reference }};{{ line.account_title }};{{ line.iban }}\n{{ end }}");
        var comma = await p.TemplateAsync("comma_" + Guid.NewGuid().ToString("N")[..6], "csv", "{{ for line in lines }}{{ line.reference }},{{ line.account_title }},{{ line.iban }}\n{{ end }}");
        var narrow = await p.TemplateAsync("narrow_" + Guid.NewGuid().ToString("N")[..6], "fixed_width", "{{ for line in lines }}{{ line.account_title | string.pad_right 18 }}{{ line.iban | string.pad_right 24 }}\n{{ end }}");
        Assert.Equal(["text_unfit:1", "text_unfit:3"], await FindingsAsync(p, await BatchAsync(comma)));
        Assert.Equal(["text_unfit:2"], await FindingsAsync(p, await BatchAsync(narrow)));
        Assert.Empty(await FindingsAsync(p, await BatchAsync(plain)));
        batch = await BatchAsync(example);
        Assert.Empty(await FindingsAsync(p, batch));
        var made = await _h.PostAsync(p.Officer, Api + batch + "/download", null, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var rows = (await p.FileAsync(made.Json.GetProperty("fileId").GetGuid())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, rows.Length);
        Assert.Contains(rows, r => r.Contains($",{firstNo},\"Khan, Ali \"\"Junior\"\"\",PK", StringComparison.Ordinal));
        Assert.Contains(rows, r => r.Contains($",{secondNo},Sana O'Neil (Pvt.) - 2,PK", StringComparison.Ordinal));

        // The company's own title, in the header.
        var other = await PaymentRig.CreateAsync(_h, fx);
        await other.EmployeeAsync(50_000m, other.Bank_(1, "remainder"));
        await _h.ExecAsync("update org.company_bank_accounts set account_title = E'Salaries\\nX' where id = $1", Ct, other.CompanyAccount);
        var header = await other.TemplateAsync("head_" + Guid.NewGuid().ToString("N")[..6], "csv", "{{ company.account_title }}\n{{ for line in lines }}{{ line.iban }}\n{{ end }}");
        var last = PaymentRig.Item(await other.BatchesAsync(await other.LockedRunAsync(), new { companyBankAccountId = other.CompanyAccount, templateId = header }), "bank_transfer").GetProperty("id").GetGuid();
        Assert.Equal(["company_text_unfit:"], await FindingsAsync(other, last));
    }

    [Fact]
    public async Task G23_R_3796_review_with_a_second_person()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        var reply = new { content = $"reference,status\n{await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where batch_id = $1", Ct, bank)},paid\n" };

        var own = await _h.PostAsync(p.Officer, Api + bank + "/status-import", reply, Ct);
        Assert.Equal(HttpStatusCode.Conflict, own.Status);
        Assert.Contains("errors.hrm.payment.reply_by_maker", own.Body, StringComparison.Ordinal);
        Assert.Equal("pending|downloaded|0", await _h.ScalarAsync<string>("""
            select l.status || '|' || b.status || '|' || (select count(*) from doc.files f where f.owner_id = b.id and f.document_type = 'bank_reply')
            from hrm.payment_lines l join hrm.payment_batches b on b.id = l.batch_id where b.id = $1
            """, Ct, bank)); // nothing changed and nothing was kept as evidence

        var done = await _h.PostAsync(p.Colleague, Api + bank + "/status-import", reply, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal((true, false), (done.Json.GetProperty("runPaid").GetBoolean(), done.Json.GetProperty("alone").GetBoolean()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where id = $1 and confirmations is not null", Ct, bank));
    }

    [Fact]
    public async Task G23_R_3796_R_3801_review_where_nobody_else_can()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        await NobodyElseAsync(p);

        // R-3801, R-3802: somebody with the right for their own records only, and somebody whose account has ended, could not do it, so they do not count; somebody for this company does.
        await _h.AssignAsync(await _h.UserAsync(Ct), await _h.RoleAsync(Ct, ["hrm.pay.payment_status.import"], [("*", "own")]), p.Rig.Company, p.Rig.Today.AddDays(-9), null, Ct);
        await _h.AssignAsync(await _h.UserAsync(Ct), await _h.RoleAsync(Ct, ["hrm.pay.payment_status.import"], [("*", "all"), ("hrm.payment_batches", "own")]), p.Rig.Company, p.Rig.Today.AddDays(-9), null, Ct);
        var second = await _h.UserAsync(Ct);
        await _h.AssignAsync(second, await _h.RoleAsync(Ct, ["hrm.pay.payment_status.import", "hrm.payment_batches.read", "hrm.payment_lines.read"], [("*", "own"), ("hrm.payment_batches", "all")]), p.Rig.Company, p.Rig.Today.AddDays(-9), null, Ct);
        async Task<string?> AnswerAsync() => (await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").GetProperty("answer").GetString();
        Assert.Equal("somebody_else", await AnswerAsync());
        await _h.ExecAsync("update iam.users set access_valid_to = $2 where id = $1", Ct, second, p.Rig.Today.AddDays(-1));
        Assert.Equal("alone", await AnswerAsync());

        // R-3796: it goes through, stands with the batch as done alone and in the security log as an override; loaded again it changes nothing and adds nothing.
        var refs = await _h.ScalarAsync<string[]>("select array_agg(payment_reference order by line_no) from hrm.payment_lines where batch_id = $1", Ct, bank);
        var reply = new { content = $"reference,status,reason\n{refs[0]},paid,\n{refs[1]},failed,Account closed\n" };
        var done = await _h.PostAsync(p.Officer, Api + bank + "/status-import", reply, Ct);
        Assert.True(done.Status == HttpStatusCode.OK && done.Json.GetProperty("alone").GetBoolean(), done.Body);
        Assert.False((await _h.PostAsync(p.Officer, Api + bank + "/status-import", reply, Ct)).Json.GetProperty("alone").GetBoolean());
        var detail = await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct);
        WebAnswers.Same("payment-batch-reply-alone", detail.Json, "status", "mode", "kind", "source", "alone", "payAgain");
        var entry = detail.Json.GetProperty("confirmations").EnumerateArray().Single();
        Assert.Equal(("reply", 2, true, p.Officer), (entry.GetProperty("source").GetString(), entry.GetProperty("lines").GetInt32(), entry.GetProperty("alone").GetBoolean(), entry.GetProperty("by").GetGuid()));
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.payment_batch.confirmed' and actor = $1 and details -> 'payload' ->> 'kind' = 'override'
              and details -> 'payload' ->> 'source' = 'reply' and details -> 'payload' ->> 'checksum' = $2
            """, Ct, p.Officer.ToString(), entry.GetProperty("checksum").GetString()));

        // The database asks for the mark here too.
        await using var owner = await _h.OwnerAsync(null, Ct);
        foreach (var wrong in new[] { "\"alone\":false,\"checksum\":\"x\"", "\"alone\":true" })
        {
            var e = await Assert.ThrowsAsync<PostgresException>(() => Access.AccessHarness.ExecAsync(owner, "update hrm.payment_batches set confirmations = confirmations || $2::jsonb where id = $1", Ct, bank,
                $$"""[{"at":"2027-01-01T00:00:00Z","by":"{{p.Officer}}","source":"reply","lines":1,{{wrong}}}]"""));
            Assert.Equal("ck_payment_batch_confirmations", e.ConstraintName);
        }
    }

    [Fact]
    public async Task G23_R_3797_a_layout_with_the_companys_own_account_in_its_header_still_takes_people_with_one_of_the_two()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, Account(p, "Number only", null, "0102030405"));
        await p.EmployeeAsync(40_000m, Account(p, "Iban only", PaymentRig.NewIban(), null));
        var run = await p.LockedRunAsync();
        var layout = await p.TemplateAsync("own_" + Guid.NewGuid().ToString("N")[..6], "csv",
            "{{ company.iban }},{{ company.account_number }}\n{{ for line in lines }}{{ line.reference }},{{ line.iban_if_any }},{{ line.account_number_if_any }}\n{{ end }}");
        var batch = PaymentRig.Item(await p.BatchesAsync(run, new { companyBankAccountId = p.CompanyAccount, templateId = layout }), "bank_transfer").GetProperty("id").GetGuid();
        Assert.Equal(["company_account_missing:"], await FindingsAsync(p, batch)); // this company's account has no number that can be read; nothing is asked of the people
    }

    [Fact]
    public async Task G23_R_3798_a_refused_part_of_a_split_salary_is_paid_to_the_account_that_takes_the_rest_once_its_own_was_closed()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var split = await p.EmployeeAsync(50_000m, p.Bank_(1, "amount", 10_000m), p.Bank_(2, "remainder"));
        var both = await p.EmployeeAsync(40_000m, p.Bank_(1, "amount", 15_000m), p.Bank_(2, "remainder"));
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        var amounts = await _h.ScalarAsync<string[]>("select array_agg(r.employment_id || ':' || l.amount::int order by l.line_no) from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where l.batch_id = $1", Ct, bank);
        int Line(Guid who, int amount) => Array.IndexOf(amounts, $"{who}:{amount}") + 1;
        await ReplyAsync(p, bank, (Line(split, 10_000), "failed"), (Line(split, 40_000), "paid"), (Line(both, 15_000), "failed"), (Line(both, 25_000), "failed"));

        // HR closes the first account of both; the second person's remaining account is another one now, so both of their parts go to it.
        async Task EndAsync(Guid who)
        {
            var row = (await _h.ScalarAsync<string>("select id || '|' || row_version from hrm.employee_bank_accounts where employment_id = $1 and priority = 1 and valid_to is null", Ct, who)).Split('|');
            var ended = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/employments/{who}/bank-accounts", new { changes = new[] { new { action = "end", id = row[0], rowVersion = long.Parse(row[1], System.Globalization.CultureInfo.InvariantCulture), validTo = PayRunRig.Iso(p.Rig.Today) } }, reason = "closed" }, Ct);
            Assert.True(ended.Status is HttpStatusCode.OK or HttpStatusCode.Created, ended.Body);
        }

        await EndAsync(split);
        await EndAsync(both);
        var rest = (await _h.ScalarAsync<string>("select id || '|' || row_version from hrm.employee_bank_accounts where employment_id = $1 and priority = 2 and valid_to is null", Ct, both)).Split('|');
        var changed = await _h.PostAsync(p.Rig.Hr, $"/api/hrm/employments/{both}/bank-accounts",
            new { changes = new[] { new { action = "change", id = rest[0], rowVersion = long.Parse(rest[1], System.Globalization.CultureInfo.InvariantCulture), effectiveFrom = PayRunRig.Iso(p.Rig.Today), iban = PaymentRig.NewIban() } }, reason = "corrected", duplicates = "review" }, Ct);
        Assert.True(changed.Status is HttpStatusCode.OK or HttpStatusCode.Created, changed.Body);
        Assert.Equal(["corrected", "corrected", "corrected"], await StatesAsync(p, run));

        var again = await ReissueAsync(p, bank, new { onlyCorrected = true }); // an internal error before
        Assert.Empty(await FindingsAsync(p, again));
        await DownloadAsync(p, again);
        var last = await ReplyAsync(p, again, (1, "paid"), (2, "paid"), (3, "paid"));
        Assert.True(last.GetProperty("runPaid").GetBoolean(), last.ToString());
        foreach (var who in new[] { split, both })
        {
            Assert.Equal(await p.NetAsync(run, who), await _h.ScalarAsync<decimal>("select sum(l.amount) from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where r.employment_id = $1 and l.status = 'paid'", Ct, who));
        }

        // Two ordinary payments of one salary to one account stay impossible.
        await using var owner = await _h.OwnerAsync(null, Ct);
        var twice = await Assert.ThrowsAsync<PostgresException>(() => Access.AccessHarness.ExecAsync(owner, """
            insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, bank_account_id, amount, status, split_note, created_at, created_by, updated_at, updated_by, row_version)
            select $2, company_id, batch_id, 'generated', result_id, source_run_id, bank_account_id, 1, 'pending', 'amount', now(), $3, now(), $3, 1 from hrm.payment_lines where batch_id = $1 and line_no = $4
            """, Ct, bank, Guid.CreateVersion7(), BaselineSeed.SystemUserId, Line(split, 40_000)));
        Assert.Equal("uq_payment_lines_result_id_bank_account_id", twice.ConstraintName);
    }

    [Fact]
    public async Task G23_R_3799_somebody_without_any_account_is_named_and_does_not_hold_up_the_corrected_ones()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var (first, corrected) = await BankedAsync(p, 50_000m);
        var (left, _) = await BankedAsync(p, 40_000m);
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);
        await ReplyAsync(p, bank, (1, "failed"), (2, "failed"));
        await corrected();
        await _h.ExecAsync("update hrm.employee_bank_accounts set valid_to = $2 where employment_id = $1", Ct, left, p.Rig.Today.AddDays(-1));
        Assert.Equal(["corrected", "none"], (await StatesAsync(p, run)).Order());

        var refused = await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { sameAccountReason = "x" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal(("errors.hrm.payment.no_current_account", 1, 1), (refused.Json.GetProperty("title").GetString(), refused.Json.GetProperty("count").GetInt32(), refused.Json.GetProperty("others").GetInt32()));
        Assert.Equal(await NoAsync(left), refused.Json.GetProperty("lines").EnumerateArray().Single().GetProperty("employeeNo").GetString());
        WebAnswers.Same("payment-no-account", refused.Json, "key", "status", "type", "title");
        var one = await ReissueAsync(p, bank, new { onlyCorrected = true });
        Assert.Equal(first, await _h.ScalarAsync<Guid>("select r.employment_id from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where l.batch_id = $1", Ct, one));
        Assert.Equal(["none"], await StatesAsync(p, run));
        Assert.Contains("no_current_account", (await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { onlyCorrected = true }, Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G23_R_3802_what_a_reversal_or_other_payments_settle_is_not_offered_again_and_another_company_is_told_nothing()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await BankedAsync(p, 50_000m);
        await BankedAsync(p, 40_000m);
        var run = await p.LockedRunAsync();
        var bank = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        await DownloadAsync(p, bank);

        // Somebody with the right in another company, who may read this one, is offered nothing.
        var elsewhere = (await PaymentRig.CreateAsync(_h, fx)).Rig.Company;
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read"], [("*", "all")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay.payment_status.import"], [("*", "all")]), elsewhere, p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(reader, Api + bank + "/detail", Ct)).Json.GetProperty("confirm").ValueKind);

        await ReplyAsync(p, bank, (1, "failed"), (2, "failed"));
        Assert.Equal(2, (await StatesAsync(p, run)).Length);

        // One is reversed, the other is paid in full by a line of a later run's batch (rows as those paths leave them; the rules are off for them).
        await using (var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fx.AdminConnectionString) { Database = TenantLogins.DatabaseName(_h.Code) }.ConnectionString))
        {
            await admin.OpenAsync(Ct);
            await Access.AccessHarness.ExecAsync(admin, "set session_replication_role = replica", Ct);
            await Access.AccessHarness.ExecAsync(admin, """
                insert into hrm.pay_result_reversals (id, company_id, result_id, reason, approved_by, reversed_at, created_at, created_by)
                select $2, company_id, result_id, 'x', $3, now(), now(), $3 from hrm.payment_lines where batch_id = $1 and line_no = 1
                """, Ct, bank, Guid.CreateVersion7(), p.Officer);
            await Access.AccessHarness.ExecAsync(admin, """
                insert into hrm.payment_lines (id, company_id, batch_id, batch_status, result_id, source_run_id, amount, status, line_no, split_note, created_at, created_by, updated_at, updated_by, row_version)
                select $2, company_id, batch_id, 'downloaded', result_id, source_run_id, amount, 'paid', 9, 'remainder', now(), $3, now(), $3, 1 from hrm.payment_lines where batch_id = $1 and line_no = 2
                """, Ct, bank, Guid.CreateVersion7(), p.Officer);
        }

        Assert.Empty(await StatesAsync(p, run));
        Assert.Equal(0, (await _h.GetAsync(p.Officer, Api + bank + "/detail", Ct)).Json.GetProperty("payAgain").GetInt32());
        Assert.Contains("nothing_failed", (await _h.PostAsync(p.Officer, Api + bank + "/reissue", new { sameAccountReason = "x" }, Ct)).Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task G23_R_3803_checking_and_cancelling_a_batch_at_the_same_moment_follow_each_other()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var batch = PaymentRig.Item(await p.BatchesAsync(await p.LockedRunAsync()), "bank_transfer").GetProperty("id").GetGuid();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await using var hold = new NpgsqlCommand("select pg_backend_pid() from hrm.payment_batches where id = $1 for update", c, tx) { Parameters = { new() { Value = batch } } };
        var holder = (int)(await hold.ExecuteScalarAsync(Ct))!;
        async Task WaitingAsync(int sessions)
        {
            for (var i = 0; await _h.ScalarAsync<long>("with recursive w as (select pid from pg_stat_activity where $1 = any(pg_blocking_pids(pid)) union select a.pid from pg_stat_activity a join w on w.pid = any(pg_blocking_pids(a.pid))) select count(*) from w", Ct, holder) < sessions; i++)
            {
                Assert.True(i < 200, "nobody waits for the batch");
                await Task.Delay(50, Ct);
            }
        }

        var cancel = _h.PostAsync(p.Officer, Api + batch + "/cancel", new { reason = "wrong" }, Ct);
        await WaitingAsync(1);
        var check = _h.PostAsync(p.Officer, Api + batch + "/validate", null, Ct);
        await WaitingAsync(2);
        await tx.RollbackAsync(Ct);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), ((await cancel).Status, (await check).Status)); // an internal error before
        Assert.Contains("not_cancellable", (await check).Body, StringComparison.Ordinal);
    }

    /// <summary>Nobody but the officer holds the right to answer for payments any more.</summary>
    private async Task NobodyElseAsync(PaymentRig p) => await _h.ExecAsync("""
        update iam.users set status = 'disabled' where id <> $1 and not is_system and exists (
            select 1 from iam.user_roles ur join iam.role_permissions rp on rp.role_id = ur.role_id join iam.permissions pe on pe.id = rp.permission_id where ur.user_id = iam.users.id and pe.code = 'hrm.pay.payment_status.import')
        """, Ct, p.Officer);
}
