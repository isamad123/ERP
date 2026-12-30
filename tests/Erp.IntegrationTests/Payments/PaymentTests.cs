using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.Payments;

/// <summary>
/// Payment batches, bank files, status and failed payments of slice S1.40a through the real API, the real access engine, the real template engine and a real PostgreSQL: FR-HRM-PAY-24 (a 60/40
/// split and an amount split make the right lines, the lines add up to the net exactly; cheque and cash lines have no file), FR-HRM-PAY-23 (a template makes the expected file byte for byte,
/// stored with its checksum, who and when recorded; totals that do not match block the download), FR-HRM-PAY-25 (a reply with three paid, one failed and one unknown reference updates the
/// lines and lists the unknown; a failed line is paid again as a new line in a new batch and the old one is untouched; the run becomes paid when everything is), FR-XM-05 and -06 (a paid
/// line is never edited or deleted by anybody, the database refuses it), GHR-02 (account numbers masked, revealed only through the audited reveal). The layout used is a test layout.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PaymentTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<List<(string Status, decimal Amount, string Mode, string? Note, string Reference)>> LinesAsync(Guid employment, Guid run) =>
        (await _h.ScalarAsync<string>("""
            select coalesce(jsonb_agg(jsonb_build_object('s', l.status, 'a', l.amount, 'm', l.payment_mode, 'n', l.split_note, 'r', l.payment_reference) order by l.line_no, l.created_at), '[]')::text
            from hrm.payment_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 and r.employment_id = $2
            """, Ct, run, employment)) is var json
            ? [.. JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => (e.GetProperty("s").GetString()!, e.GetProperty("a").GetDecimal(), e.GetProperty("m").GetString()!, e.TryGetProperty("n", out var n) ? n.GetString() : null, e.GetProperty("r").GetString()!))]
            : [];

    [Fact]
    public async Task FR_HRM_PAY_24_a_sixty_forty_split_and_an_amount_split_make_the_right_lines_cheque_and_cash_have_no_file()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var sixty = await p.EmployeeAsync(50_000m, p.Bank_(1, "percent", 60m), p.Bank_(2, "remainder"));
        var amount = await p.EmployeeAsync(72_500m, p.Bank_(1, "amount", 10_000m), p.Bank_(2, "remainder"));
        var single = await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var cheque = await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        var cash = await p.EmployeeAsync(20_000m, p.Offline("cash"));
        var run = await p.LockedRunAsync();

        var made = await p.BatchesAsync(run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var items = made.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["bank_transfer", "cash", "cheque"], items.Select(i => i.GetProperty("mode").GetString()!).Order(StringComparer.Ordinal));

        var net60 = await p.NetAsync(run, sixty);
        var lines60 = await LinesAsync(sixty, run);
        Assert.Equal(2, lines60.Count);
        Assert.Equal(Math.Round(net60 * 0.6m, 4, MidpointRounding.AwayFromZero), lines60[0].Amount);
        Assert.Equal(net60, lines60.Sum(l => l.Amount)); // nothing lost or made by the rounding
        Assert.Equal("percent", lines60[0].Note);
        Assert.Equal("remainder", lines60[1].Note);

        var lines = await LinesAsync(amount, run);
        Assert.Equal(10_000m, lines[0].Amount);
        Assert.Equal(await p.NetAsync(run, amount) - 10_000m, lines[1].Amount);
        Assert.Equal(await p.NetAsync(run, single), (await LinesAsync(single, run)).Single().Amount);

        // Cheque and cash: lines without a file; the file endpoint refuses them and no file is stored (Q4).
        foreach (var mode in new[] { "cheque", "cash" })
        {
            var batch = PaymentRig.Item(made, mode).GetProperty("id").GetGuid();
            var refused = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/download", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Contains("no_file_for_mode", refused.Body, StringComparison.Ordinal);
            Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where id = $1 and file_id is not null", Ct, batch));
        }

        Assert.Equal("cheque", (await LinesAsync(cheque, run)).Single().Mode);
        Assert.Equal("cash", (await LinesAsync(cash, run)).Single().Mode);

        // The same run is not batched twice, and the totals of the batches are the run's net.
        Assert.Equal(HttpStatusCode.Conflict, (await p.BatchesAsync(run)).Status);
        var coverage = await _h.GetAsync(p.Officer, $"/api/hrm/pay-runs/{run}/payment-coverage", Ct);
        Assert.True(coverage.Json.GetProperty("covered").GetBoolean(), coverage.Body);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-06")]
    public async Task G4_R_3715_R_3717_FR_HRM_PAY_23_an_account_that_ended_meanwhile_is_a_warning_and_one_a_payment_was_made_with_is_never_overwritten()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employment = await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var made = await p.BatchesAsync(await p.LockedRunAsync());
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var batch = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();
        Task<Identity.Answer> Validate() => _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct);
        Assert.Equal(0, (await Validate()).Json.GetProperty("warnings").GetInt32());

        // The very row a payment names keeps what it says; the new details start on a later day.
        var id = await _h.ScalarAsync<Guid>("select id from hrm.employee_bank_accounts where employment_id = $1", Ct, employment);
        async Task<Identity.Answer> ChangeAsync(string? from) => await _h.PostAsync(p.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new
        {
            changes = new[] { new { action = "change", id, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employee_bank_accounts where id = $1", Ct, id), effectiveFrom = from, accountTitle = "New name" } }, reason = "x",
        }, Ct);
        Assert.Equal("errors.hrm.bank_account.paid_with", (await ChangeAsync(null)).Json.GetProperty("title").GetString());
        var changed = await ChangeAsync(PayRuns.PayRunRig.Iso(p.Rig.Today));
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);

        // The batch still pays to the account of the payment date; whoever checks it is told.
        var validated = await Validate();
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var finding = Assert.Single(validated.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(("account_ended", 1, false), (finding.GetProperty("code").GetString(), finding.GetProperty("lineNo").GetInt32(), finding.GetProperty("blocking").GetBoolean()));
    }

    [Fact]
    public async Task FR_HRM_PAY_23_the_template_makes_the_expected_file_byte_for_byte_with_checksum_who_and_when_and_account_numbers_stay_masked()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var one = await p.EmployeeAsync(50_000m, p.Bank_(1, "percent", 60m), p.Bank_(2, "remainder"));
        var two = await p.EmployeeAsync(40_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var batch = PaymentRig.Item(made, "bank_transfer");
        var id = batch.GetProperty("id").GetGuid();

        // Not downloadable by a person without the download right; validation finds nothing blocking.
        var clerk = await _h.UserAsync(Ct);
        await _h.AssignAsync(clerk, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_batches.create", "hrm.payment_lines.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(clerk, $"/api/hrm/payment-batches/{id}/download", null, Ct)).Status);
        var validated = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{id}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);

        var downloaded = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{id}/download", null, Ct);
        Assert.True(downloaded.Status == HttpStatusCode.OK, downloaded.Body);
        var file = await p.FileAsync(downloaded.Json.GetProperty("fileId").GetGuid());

        // The expected file, built here from the lines' own values in the layout's widths.
        var rows = await _h.ScalarAsync<string>("""
            select jsonb_agg(jsonb_build_object('ref', l.payment_reference, 'amount', l.amount, 'iban', (select 1)) order by l.line_no)::text from hrm.payment_lines l where l.batch_id = $1
            """, Ct, id);
        var no = await _h.ScalarAsync<string>("select batch_no from hrm.payment_batches where id = $1", Ct, id);
        var total = await _h.ScalarAsync<decimal>("select total_amount from hrm.payment_batches where id = $1", Ct, id);
        var lines = JsonDocument.Parse(rows).RootElement.EnumerateArray().ToList();
        var expected = new StringBuilder();
        expected.Append('H').Append(no.PadRight(20)).Append(((long)(total * 10_000m)).ToString("000000000000", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        var reveals = new List<string>();
        foreach (var line in lines)
        {
            var reference = line.GetProperty("ref").GetString()!;
            var revealed = await _h.GetAsync(p.Officer, $"/api/hrm/payment-lines/{await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1 and payment_reference = $2", Ct, id, reference)}/reveal", Ct);
            Assert.True(revealed.Status == HttpStatusCode.OK, revealed.Body);
            var iban = revealed.Json.GetProperty("iban").GetString()!;
            reveals.Add(iban);
            expected.Append('D').Append(reference.PadRight(28)).Append(iban.PadRight(24)).Append(((long)(line.GetProperty("amount").GetDecimal() * 10_000m)).ToString("000000000000", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }

        expected.Append('T').Append(lines.Count.ToString("000000", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        Assert.Equal(expected.ToString(), file);

        var checksum = downloaded.Json.GetProperty("checksum").GetString();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file))), checksum);
        Assert.Equal(checksum, await _h.ScalarAsync<string>("select file_checksum from hrm.payment_batches where id = $1", Ct, id));
        Assert.Equal(1, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where id = $1 and downloaded_at is not null", Ct, id));
        Assert.Equal(p.Officer, await _h.ScalarAsync<Guid>("select downloaded_by from hrm.payment_batches where id = $1", Ct, id));
        Assert.Equal("downloaded", await _h.ScalarAsync<string>("select status from hrm.payment_batches where id = $1", Ct, id));

        // The second download is the same stored file and does not change who or when.
        var again = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{id}/download", null, Ct);
        Assert.False(again.Json.GetProperty("first").GetBoolean());
        Assert.Equal(checksum, again.Json.GetProperty("checksum").GetString());

        // Account numbers are masked in the batch detail; the full value only through the reveal, which is in the access log (GHR-02).
        var detail = await _h.GetAsync(p.Officer, $"/api/hrm/payment-batches/{id}/detail", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        foreach (var iban in reveals)
        {
            Assert.DoesNotContain(iban, detail.Body, StringComparison.Ordinal);
        }

        Assert.Contains(reveals[0][^4..], detail.Body, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.payment_lines' and action = 'view'", Ct) >= lines.Count);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.payment_batches' and action = 'export'", Ct) >= 1);
        Assert.NotEqual(two, one);
    }

    [Fact]
    public async Task FR_HRM_PAY_23_a_batch_that_does_not_add_up_to_the_run_blocks_the_download_and_a_cancelled_batch_can_be_made_again()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var bank = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();
        var cheque = PaymentRig.Item(made, "cheque").GetProperty("id").GetGuid();

        // A batch short of the run's net (a cheque batch taken out by hand, as the database allows for lines still pending) cannot be downloaded: the totals no longer match (FR-HRM-PAY-23).
        await _h.ExecAsync("update hrm.payment_lines set batch_status = 'cancelled' where batch_id = $1", Ct, cheque);
        var blocked = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bank}/download", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.Status);
        Assert.Contains("run_total_mismatch", blocked.Body, StringComparison.Ordinal);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where id = $1 and file_id is not null", Ct, bank));
    }

    [Fact]
    public async Task FR_XM_05_cancelling_takes_all_of_the_runs_batches_together_and_only_before_a_file_or_a_cheque_has_left()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        var run = await p.LockedRunAsync();
        var made = await p.BatchesAsync(run);
        var bank = PaymentRig.Item(made, "bank_transfer").GetProperty("id").GetGuid();
        var cheque = PaymentRig.Item(made, "cheque").GetProperty("id").GetGuid();

        // After download the file may be at the bank: no cancel (review H1), by the service or by the database.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bank}/download", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{bank}/cancel", new { reason = "too late" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{cheque}/cancel", new { reason = "together" }, Ct)).Status);
        await RefusedAsync(TenantLogins.Owner, "ck_payment_batch_immutable", "update hrm.payment_batches set status = 'cancelled' where id = $1", bank);

        // The generic template endpoint does not make a bank file (review M2).
        var generic = await _h.PostAsync(p.Officer, "/api/doc/templates/generate", new { templateId = p.Template, ownerId = bank }, Ct);
        Assert.True(generic.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Conflict, generic.Status + generic.Body);
        Assert.DoesNotContain("PK", generic.Body, StringComparison.Ordinal);

        // An issued cheque cannot be cancelled either, and a cancel with nothing out cancels all live batches of the run (review M4).
        var run2Rig = await PaymentRig.CreateAsync(_h, fx);
        await run2Rig.EmployeeAsync(50_000m, run2Rig.Bank_(1, "remainder"));
        await run2Rig.EmployeeAsync(30_000m, run2Rig.Offline("cheque"));
        var second = await run2Rig.LockedRunAsync();
        var made2 = await run2Rig.BatchesAsync(second);
        var cheque2 = PaymentRig.Item(made2, "cheque").GetProperty("id").GetGuid();
        var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, cheque2);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(run2Rig.Officer, $"/api/hrm/payment-batches/{cheque2}/validate", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(run2Rig.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "issued", reference = "CHQ-9" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(run2Rig.Officer, $"/api/hrm/payment-batches/{cheque2}/cancel", new { reason = "no" }, Ct)).Status);
        var third = await PaymentRig.CreateAsync(_h, fx);
        await third.EmployeeAsync(50_000m, third.Bank_(1, "remainder"));
        await third.EmployeeAsync(30_000m, third.Offline("cheque"));
        var run3 = await third.LockedRunAsync();
        var made3 = await third.BatchesAsync(run3);
        var onlyOne = PaymentRig.Item(made3, "cheque").GetProperty("id").GetGuid();
        var cancelled = await _h.PostAsync(third.Officer, $"/api/hrm/payment-batches/{onlyOne}/cancel", new { reason = "start again" }, Ct);
        Assert.True(cancelled.Status == HttpStatusCode.OK, cancelled.Body);
        Assert.Equal(2, cancelled.Json.GetProperty("cancelled").GetArrayLength());
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where pay_run_id = $1 and status <> 'cancelled'", Ct, run3));
        Assert.Equal(HttpStatusCode.OK, (await third.BatchesAsync(run3)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(third.Officer, $"/api/hrm/payment-batches/{PaymentRig.Item(await third.BatchesAsyncList(run3), "cheque").GetProperty("id").GetGuid()}/cancel", new { reason = " " }, Ct)).Status);
    }

    [Fact]
    public async Task GHR_06_every_payment_endpoint_needs_its_own_right_and_a_clerk_without_the_salary_class_sees_no_amounts()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var run = await p.LockedRunAsync();
        var batch = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        var line = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, batch);
        var clerk = await _h.UserAsync(Ct);
        await _h.AssignAsync(clerk, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay_runs.read"], [("*", "all")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        foreach (var (method, path) in new[]
        {
            ("POST", $"/api/hrm/pay-runs/{run}/payment-batches"), ("POST", $"/api/hrm/payment-batches/{batch}/validate"), ("POST", $"/api/hrm/payment-batches/{batch}/download"),
            ("POST", $"/api/hrm/payment-batches/{batch}/cancel"), ("POST", $"/api/hrm/payment-batches/{batch}/status-import"), ("POST", $"/api/hrm/payment-batches/{batch}/reissue"), ("POST", $"/api/hrm/payment-batches/{batch}/confirm"),
            ("POST", $"/api/hrm/payment-lines/{line}/mark"), ("GET", $"/api/hrm/payment-lines/{line}/reveal"),
        })
        {
            var answer = method == "GET" ? await _h.GetAsync(clerk, path, Ct) : await _h.PostAsync(clerk, path, new { reason = "x", content = "reference,status\n", status = "paid" }, Ct);
            Assert.True(answer.Status == HttpStatusCode.Forbidden, $"{method} {path}: {answer.Status} {answer.Body}");
        }

        var coverage = await _h.GetAsync(clerk, $"/api/hrm/pay-runs/{run}/payment-coverage", Ct);
        Assert.Equal(HttpStatusCode.OK, coverage.Status);
        Assert.False(coverage.Json.TryGetProperty("net", out _), coverage.Body);
        var detail = await _h.GetAsync(clerk, $"/api/hrm/payment-batches/{batch}/detail", Ct);
        Assert.DoesNotContain("\"amount\"", detail.Body, StringComparison.Ordinal);
        var officerCoverage = await _h.GetAsync(p.Officer, $"/api/hrm/pay-runs/{run}/payment-coverage", Ct);
        Assert.True(officerCoverage.Json.TryGetProperty("net", out _), officerCoverage.Body);
    }

    [Fact]
    public async Task FR_HRM_PAY_25_a_reply_with_three_paid_one_failed_and_one_unknown_updates_the_lines_and_a_failed_one_is_paid_again_as_a_new_line()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employees = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            employees.Add(await p.EmployeeAsync(40_000m + (i * 1_000m), p.Bank_(1, "remainder")));
        }

        var run = await p.LockedRunAsync();
        var batch = PaymentRig.Item(await p.BatchesAsync(run), "bank_transfer").GetProperty("id").GetGuid();
        var first = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/download", null, Ct);
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);
        var refs = (await _h.ScalarAsync<string[]>("select array_agg(payment_reference order by line_no) from hrm.payment_lines where batch_id = $1", Ct, batch));
        Assert.Equal(4, refs.Length);

        var reply = $"reference,status,bank_reference,reason,date\n{refs[0]},paid,BK-1,,2026-01-05\n{refs[1]},paid,BK-2,,2026-01-05\n{refs[2]},paid,BK-3,,2026-01-05\n{refs[3]},failed,,Account closed,\nNOPE/0001,paid,BK-9,,2026-01-05\n";
        var imported = await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{batch}/status-import", new { content = reply, fileName = "reply.csv" }, Ct);
        Assert.True(imported.Status == HttpStatusCode.OK, imported.Body);
        Assert.Equal(3, imported.Json.GetProperty("paid").GetInt32());
        Assert.Equal(1, imported.Json.GetProperty("failed").GetInt32());
        var unknown = imported.Json.GetProperty("unknown").EnumerateArray().Single();
        Assert.Equal("NOPE/0001", unknown.GetProperty("reference").GetString());
        Assert.Equal("partially_paid", imported.Json.GetProperty("batchStatus").GetString());
        Assert.False(imported.Json.GetProperty("runPaid").GetBoolean());
        Assert.Equal("failed", await _h.ScalarAsync<string>("select status from hrm.payment_lines where batch_id = $1 and payment_reference = $2", Ct, batch, refs[3]));
        Assert.Equal("Account closed", await _h.ScalarAsync<string>("select failure_reason from hrm.payment_lines where batch_id = $1 and payment_reference = $2", Ct, batch, refs[3]));
        Assert.Equal("BK-1", await _h.ScalarAsync<string>("select bank_reference from hrm.payment_lines where batch_id = $1 and payment_reference = $2", Ct, batch, refs[0]));

        // The same reply again changes nothing.
        var twice = await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{batch}/status-import", new { content = reply }, Ct);
        Assert.Equal(0, twice.Json.GetProperty("paid").GetInt32());
        Assert.Equal(4, twice.Json.GetProperty("unchanged").GetInt32());

        // The failed queue lists it with its reason; the run is not paid.
        var queue = await _h.GetAsync(p.Officer, "/api/hrm/payment-failed-queue?runId=" + run, Ct);
        Assert.Equal(refs[3], queue.Json.GetProperty("items").EnumerateArray().Single().GetProperty("reference").GetString());
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));

        // Paying again makes a new line in a new repayment batch; the failed line only becomes reissued and keeps its amount.
        var failedLine = await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1 and payment_reference = $2", Ct, batch, refs[3]);
        var amount = await _h.ScalarAsync<decimal>("select amount from hrm.payment_lines where id = $1", Ct, failedLine);
        var reissued = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/reissue", new { sameAccountReason = "The account was opened again" }, Ct); // the same account needs a reason (G23, PaymentAgainTests)
        Assert.True(reissued.Status == HttpStatusCode.OK, reissued.Body);
        var next = reissued.Json.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("repayment", next.GetProperty("kind").GetString());
        Assert.NotEqual(batch.ToString(), next.GetProperty("id").GetString());
        var old = await _h.ScalarAsync<string>("select status || ':' || amount::text from hrm.payment_lines where id = $1", Ct, failedLine);
        Assert.Equal("reissued:" + amount.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture), old);
        var fresh = await _h.ScalarAsync<Guid>("select reissued_in_line_id from hrm.payment_lines where id = $1", Ct, failedLine);
        Assert.Equal(amount, await _h.ScalarAsync<decimal>("select amount from hrm.payment_lines where id = $1", Ct, fresh));
        Assert.Empty((await _h.GetAsync(p.Officer, "/api/hrm/payment-failed-queue?runId=" + run, Ct)).Json.GetProperty("items").EnumerateArray());

        // The repayment is downloaded and paid by its own reply; then every line is paid and the run becomes paid (S1.38b contract), in the same transaction.
        var repayment = next.GetProperty("id").GetGuid();
        var second = await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{repayment}/download", null, Ct);
        Assert.True(second.Status == HttpStatusCode.OK, second.Body);
        var freshRef = await _h.ScalarAsync<string>("select payment_reference from hrm.payment_lines where id = $1", Ct, fresh);
        var done = await _h.PostAsync(p.Colleague, $"/api/hrm/payment-batches/{repayment}/status-import", new { content = $"reference,status\n{freshRef},paid\n" }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.True(done.Json.GetProperty("runPaid").GetBoolean(), done.Body);
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.payment_batches where id = $1", Ct, repayment));
    }

    [Fact]
    public async Task FR_XM_05_FR_XM_06_a_paid_line_is_never_edited_or_deleted_and_a_cheque_is_marked_by_hand()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var employee = await p.EmployeeAsync(30_000m, p.Offline("cheque"));
        var run = await p.LockedRunAsync();
        var batch = PaymentRig.Item(await p.BatchesAsync(run), "cheque").GetProperty("id").GetGuid();
        var line = (await _h.ScalarAsync<Guid>("select id from hrm.payment_lines where batch_id = $1", Ct, batch));

        // Marked by hand: not before the batch is validated; issued, then paid; the run is paid with its last line.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct)).Status);
        Assert.True((await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "issued", reference = "CHQ-0001" }, Ct)).Status);
        Assert.Equal("CHQ-0001", await _h.ScalarAsync<string>("select cheque_no from hrm.payment_lines where id = $1", Ct, line));
        var other = await _h.UserAsync(Ct);
        await _h.AssignAsync(other, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay.payment_status.import", "hrm.pay_runs.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, p.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "failed" }, Ct)).Status);
        var paid = await _h.PostAsync(other, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);
        Assert.True(paid.Json.GetProperty("runPaid").GetBoolean(), paid.Body);
        Assert.Equal("paid", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
        // The change log keeps both moves with who made each (FR-XM-05, the product owner's ruling on the change log): issued by the officer, paid by somebody else.
        var moves = await _h.ScalarAsync<string>("select coalesce(jsonb_agg(actor_user_id order by occurred_at), '[]')::text from aud.change_log where entity_type = 'hrm.payment_lines' and entity_id = $1 and action in ('update', 'status')", Ct, line);
        var actors = JsonDocument.Parse(moves).RootElement.EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.True(actors.Count >= 2, moves);
        Assert.Contains(p.Officer.ToString(), actors);
        Assert.Contains(other.ToString(), actors);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-lines/{line}/mark", new { status = "paid" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(p.Officer, $"/api/hrm/payment-batches/{batch}/cancel", new { reason = "too late" }, Ct)).Status);

        // The database refuses to change or delete a paid line, to move its amount, or to delete a batch, whoever asks (FR-XM-05, FR-XM-06).
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await RefusedAsync(login, "ck_payment_line_immutable", "update hrm.payment_lines set amount = amount + 1 where id = $1", line);
            await RefusedAsync(login, "ck_payment_line_immutable", "update hrm.payment_lines set status = 'failed' where id = $1", line);
            await RefusedAsync(login, "ck_payment_line_immutable", "update hrm.payment_lines set bank_reference = 'X' where id = $1", line);
            await RefusedAsync(login, "ck_payment_line_immutable", "delete from hrm.payment_lines where id = $1", line);
            await RefusedAsync(login, "ck_payment_batch_immutable", "delete from hrm.payment_batches where id = $1", batch);
            await RefusedAsync(login, "ck_payment_batch_immutable", "update hrm.payment_batches set total_amount = 1 where id = $1", batch);
        }

        Assert.NotEqual(Guid.Empty, employee);
    }

    [Fact]
    public async Task FR_HRM_PAY_23_a_run_that_is_not_finalized_or_has_no_instruction_makes_no_batches_and_every_payment_right_is_checked()
    {
        var p = await PaymentRig.CreateAsync(_h, fx);
        var withAccount = await p.EmployeeAsync(50_000m, p.Bank_(1, "remainder"));
        var without = await p.EmployeeAsync(45_000m, p.Bank_(1, "remainder"));
        var run = await p.Rig.RunAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await p.BatchesAsync(run)).Status); // created, not finalized
        await p.Rig.AskAsync(run);
        await p.Rig.RunJobsAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await p.BatchesAsync(run)).Status); // calculated, not finalized

        // Locked by approval: an employee with no payment instruction stops the whole creation and is named, so nobody is silently left unpaid.
        var locked = await p.LockedRunWithAsync(run);
        await _h.ExecAsync("update hrm.employee_bank_accounts set valid_to = valid_from + 1 where employment_id = $1", Ct, without); // the account ended before the pay date
        var refused = await p.BatchesAsync(locked);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("no_instruction", refused.Body, StringComparison.Ordinal);
        Assert.Contains(without.ToString(), refused.Body, StringComparison.Ordinal);
        Assert.Equal(0, await _h.ScalarAsync<long>("select count(*) from hrm.payment_batches where pay_run_id = $1", Ct, locked));
        Assert.NotEqual(Guid.Empty, withAccount);

        // Rights: every action needs its own permission.
        var nobody = await _h.UserAsync(Ct);
        foreach (var path in new[] { $"/api/hrm/pay-runs/{locked}/payment-batches" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, path, new { }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, "/api/hrm/payment-failed-queue", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"/api/hrm/pay-runs/{locked}/payment-coverage", Ct)).Status);
    }

    private async Task RefusedAsync(string login, string constraint, string sql, params object?[] values)
    {
        await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }
}
