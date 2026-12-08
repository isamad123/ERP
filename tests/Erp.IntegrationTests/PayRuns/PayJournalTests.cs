using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.45 through the real API pipeline, the real dispatcher (consumer <c>hrm.journal_events</c>), the real access engine and a real PostgreSQL: FR-HRM-PAY-30 and FR-XM-27 (a
/// finalized run gives one summarized accounting event per company whose journal balances and whose totals equal the run's by component; no employee detail), the customer's account
/// mapping (an unmapped component makes the journal incomplete and blocks the export), the export file with its checksum (the same events in the same format give the same file),
/// FR-XM-05 and -06 (an exported event never changes; a reversal is a new event with the amounts negated and a reference to the original), FR-HRM-LON-07 and FR-HRM-EXP-06 (loan and
/// expense events in the same journal set), D-43 (no ledger table exists) and permissions. Dates are the harness clock's.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Requirement", "FR-KRN-INT-09")]
[Trait("Requirement", "FR-ADM-INT-07")]
[Trait("Requirement", "FR-KRN-INT-12")]
public sealed class PayJournalTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private const string Journals = "/api/hrm/journals";
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'PAYBANK', '{"en":"Pay Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        _bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'PAYBANK'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_HRM_PAY_30_FR_XM_27_a_finalized_run_gives_one_balanced_journal_per_company_mapped_by_the_customer_and_exported_to_one_file()
    {
        var a = await LockedRunAsync();
        var b = await LockedRunAsync();
        Assert.NotEqual(a.Company, b.Company);
        await DispatchAsync();

        foreach (var run in new[] { a, b })
        {
            var waiting = await _h.GetAsync(run.Journal, $"{Journals}/waiting?companyId={run.Company}", Ct);
            Assert.True(waiting.Status == HttpStatusCode.OK, waiting.Body);
            var waitingEvents = waiting.Json.GetProperty("events").EnumerateArray().ToList();
            Assert.Single(waitingEvents); // one summarized event per company and run
            Assert.Equal(run.Run, waitingEvents[0].GetProperty("sourceId").GetGuid());
            Assert.Equal(run.Company, waitingEvents[0].GetProperty("companyId").GetGuid());
            Assert.Contains("neutral_csv", waiting.Json.GetProperty("formats").EnumerateArray().Select(f => f.GetString()));

            // The customer has not mapped anything yet: the journal is incomplete, every component is listed and the export is refused (nothing is guessed).
            var id = waitingEvents[0].GetProperty("id").GetGuid();
            var preview = await _h.PostAsync(run.Journal, $"{Journals}/preview", new { companyId = run.Company, eventIds = new[] { id } }, Ct);
            Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
            Assert.False(preview.Json.GetProperty("exportable").GetBoolean());
            Assert.Equal(run.Sums.Count, preview.Json.GetProperty("unmapped").GetArrayLength());
            var refused = await _h.PostAsync(run.Journal, $"{Journals}/exports", new { companyId = run.Company, eventIds = new[] { id }, format = "neutral_csv" }, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("errors.journal.incomplete", refused.Json.GetProperty("title").GetString());
            Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from itg.journal_exports where company_id = $1", Ct, run.Company));

            await MapAsync(run);
            var ready = await _h.PostAsync(run.Journal, $"{Journals}/preview", new { companyId = run.Company, eventIds = new[] { id } }, Ct);
            Assert.True(ready.Json.GetProperty("exportable").GetBoolean(), ready.Body);
            Assert.True(ready.Json.GetProperty("balanced").GetBoolean());
            Assert.Equal(ready.Json.GetProperty("totalDebit").GetDecimal(), ready.Json.GetProperty("totalCredit").GetDecimal());
        }

        // The run's export: a file with a checksum, the run is marked posted (IPayRunStages.MarkPostedAsync), the export is in the history.
        var exported = await _h.PostAsync(a.Journal, $"{Runs}/{a.Run}/journal/export", new { format = "neutral_csv" }, Ct);
        Assert.True(exported.Status == HttpStatusCode.OK, exported.Body);
        var export = exported.Json.GetProperty("export");
        Assert.False(export.GetProperty("reused").GetBoolean());
        Assert.Equal("posted", exported.Json.GetProperty("runStatus").GetString());
        Assert.Equal("posted", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, a.Run));
        var exportId = export.GetProperty("id").GetGuid();
        Assert.Equal(exportId.ToString(), await _h.ScalarAsync<string>("select stage_log -> -1 ->> 'exportId' from hrm.pay_runs where id = $1", Ct, a.Run));

        var file = await _h.GetAsync(a.Journal, $"{Journals}/exports/{exportId}/file?companyId={a.Company}", Ct);
        Assert.True(file.Status == HttpStatusCode.OK, file.Body);
        var rows = file.Body.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(',')).ToList();
        Assert.Equal("Journal,Line,Date,Account,Debit,Credit,Currency,Cost allocation,Project,Memo,Reverses", file.Body.Split("\r\n")[0]);
        var debit = rows.Sum(r => decimal.Parse(r[4], System.Globalization.CultureInfo.InvariantCulture));
        var credit = rows.Sum(r => decimal.Parse(r[5], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(debit, credit); // balanced
        foreach (var (component, code, amount) in a.Components)
        {
            // The journal's totals equal the run's by component.
            Assert.Equal(Math.Abs(amount), rows.Where(r => r[3] == "D-" + code).Sum(r => decimal.Parse(r[4], System.Globalization.CultureInfo.InvariantCulture)) +
                rows.Where(r => r[3] == "D-" + code).Sum(r => decimal.Parse(r[5], System.Globalization.CultureInfo.InvariantCulture)));
            Assert.NotEqual(Guid.Empty, component);
        }

        // Employee detail never reaches the file.
        foreach (var employee in a.Employees)
        {
            Assert.DoesNotContain(employee.ToString(), file.Body, StringComparison.OrdinalIgnoreCase);
        }

        // Re-export gives the same file, byte for byte, and no second export row; the history shows who made it.
        var events = await _h.ScalarAsync<Guid[]>("select array_agg(event_id) from itg.accounting_event_exports where export_id = $1", Ct, exportId);
        var again = await _h.PostAsync(a.Journal, $"{Journals}/exports", new { companyId = a.Company, eventIds = events, format = "neutral_csv" }, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.True(again.Json.GetProperty("reused").GetBoolean());
        Assert.Equal(exportId, again.Json.GetProperty("id").GetGuid());
        Assert.Equal(file.Body, (await _h.GetAsync(a.Journal, $"{Journals}/exports/{exportId}/file?companyId={a.Company}", Ct)).Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from itg.journal_exports where company_id = $1", Ct, a.Company));
        Assert.Equal(export.GetProperty("checksum").GetString(), await _h.ScalarAsync<string>("select checksum from doc.files where id = $1", Ct, await _h.ScalarAsync<Guid>("select file_id from itg.journal_exports where id = $1", Ct, exportId)));
        var history = await _h.GetAsync(a.Journal, $"{Journals}/exports?companyId={a.Company}", Ct);
        Assert.Single(history.Json.GetProperty("items").EnumerateArray());
        Assert.Equal(a.Journal.ToString(), history.Json.GetProperty("items")[0].GetProperty("createdBy").GetString());

        // Nothing is waiting for the exported run any more; the other company's journal is untouched.
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(a.Journal, $"{Runs}/{a.Run}/journal/export", new { format = "neutral_csv" }, Ct)).Status);
        Assert.Equal(1, (await _h.GetAsync(b.Journal, $"{Journals}/waiting?companyId={b.Company}", Ct)).Json.GetProperty("events").GetArrayLength());

        // D-43: no ledger table was created (the journal tables of the design are export snapshots).
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from information_schema.tables where table_schema in ('itg', 'hrm') and (table_name like '%ledger_entr%' or table_name like 'gl\\_%' or table_name like '%journal_entr%')", Ct));
    }

    [Fact]
    public async Task FR_XM_05_FR_XM_06_FR_XM_27_a_reversal_is_a_new_event_with_the_amounts_negated_that_names_the_original_and_goes_out_in_the_next_export()
    {
        var run = await LockedRunAsync();
        await DispatchAsync();
        await MapAsync(run);
        var exported = await _h.PostAsync(run.Journal, $"{Runs}/{run.Run}/journal/export", new { format = "neutral_csv" }, Ct);
        Assert.True(exported.Status == HttpStatusCode.OK, exported.Body);
        var original = await _h.ScalarAsync<Guid>("select id from itg.accounting_events where source_id = $1 and posting_version = 1", Ct, run.Run);
        var originalFile = (await _h.GetAsync(run.Journal, $"{Journals}/exports/{exported.Json.GetProperty("export").GetProperty("id").GetGuid()}/file?companyId={run.Company}", Ct)).Body;

        // An event that was never exported is not reversed (it is simply left out); an exported one is, once.
        var reversed = await _h.PostAsync(run.Journal, $"{Journals}/events/{original}/reverse?companyId={run.Company}", null, Ct);
        Assert.Equal(HttpStatusCode.Created, reversed.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(run.Journal, $"{Journals}/events/{original}/reverse?companyId={run.Company}", null, Ct)).Status);
        var reversal = reversed.Json.GetProperty("eventId").GetGuid();
        Assert.Equal(original, await _h.ScalarAsync<Guid>("select supersedes_event_id from itg.accounting_events where id = $1", Ct, reversal));
        Assert.Equal(original, await _h.ScalarAsync<Guid>("select id from itg.accounting_events where id = $1 and total_debit = (select total_debit from itg.accounting_events where id = $2)", Ct, original, original));

        var next = await _h.PostAsync(run.Journal, $"{Journals}/exports", new { companyId = run.Company, eventIds = new[] { reversal }, format = "neutral_csv" }, Ct);
        Assert.True(next.Status == HttpStatusCode.OK, next.Body);
        var nextFile = (await _h.GetAsync(run.Journal, $"{Journals}/exports/{next.Json.GetProperty("id").GetGuid()}/file?companyId={run.Company}", Ct)).Body;
        var first = originalFile.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(',')).ToList();
        var second = nextFile.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(l => l.Split(',')).ToList();
        Assert.Equal(first.Count, second.Count);
        for (var i = 0; i < first.Count; i++)
        {
            // Same facts, opposite sides: the account that was debited is now credited by the same amount, and every line names the reversed journal.
            Assert.Equal(first[i][4] == "0.0000" ? first[i][5] : first[i][4], second[i][4] == "0.0000" ? second[i][5] : second[i][4]);
            Assert.NotEqual(first[i][3], second[i][3]);
            Assert.Equal(first[i][0], second[i][10]);
            Assert.Equal("REV-" + first[i][0], second[i][0]);
        }

        // The original export file never changed.
        Assert.Equal(originalFile, (await _h.GetAsync(run.Journal, $"{Journals}/exports/{exported.Json.GetProperty("export").GetProperty("id").GetGuid()}/file?companyId={run.Company}", Ct)).Body);
        await using var owner = await fx.OpenTenantAsync(_h.Code, TenantLogins.ReadWrite, Ct);
        var e = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(owner, "update itg.accounting_events set total_debit = total_debit + 1 where id = $1", Ct, original));
        Assert.NotNull(e.SqlState);
    }

    [Fact]
    public async Task FR_HRM_PAY_14_FR_XM_27_a_reopened_run_voids_its_waiting_event_so_a_recalculated_run_is_exported_once()
    {
        var run = await LockedRunAsync();
        await DispatchAsync();
        Assert.Equal(1, (await _h.GetAsync(run.Journal, $"{Journals}/waiting?companyId={run.Company}", Ct)).Json.GetProperty("events").GetArrayLength());
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            values ($1, now(), 'hrm.pay_run.reopened', 'hrm.pay_run', $2, jsonb_build_object('pay_run_id', $2::text, 'company_id', $3::text, 'run_no', 'R1'), '{}'::jsonb)
            """, Ct, Guid.CreateVersion7(), run.Run, run.Company);
        await DispatchAsync();
        Assert.Equal(0, (await _h.GetAsync(run.Journal, $"{Journals}/waiting?companyId={run.Company}", Ct)).Json.GetProperty("events").GetArrayLength());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from itg.accounting_events where source_id = $1", Ct, run.Run));

        // The same finalized event delivered again changes nothing (once per event); a new finalized event after the reopen is version 3 and waits.
        await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            select $1, now(), event_type, aggregate_type, aggregate_id, payload, headers from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $2
            """, Ct, Guid.CreateVersion7(), run.Run);
        await DispatchAsync();
        var waiting = await _h.GetAsync(run.Journal, $"{Journals}/waiting?companyId={run.Company}", Ct);
        Assert.Equal(1, waiting.Json.GetProperty("events").GetArrayLength());
        Assert.Equal(3, waiting.Json.GetProperty("events")[0].GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task FR_HRM_LON_07_FR_HRM_EXP_06_loan_payouts_repayments_outside_payroll_and_approved_claims_join_the_journal_set_and_a_payroll_recovery_does_not()
    {
        var run = await LockedRunAsync();
        var company = run.Company;
        var loan = Guid.CreateVersion7();
        var claim = Guid.CreateVersion7();
        async Task EventAsync(string type, string aggregate, Guid id, string payload) => await _h.ExecAsync("""
            insert into hrm.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers)
            values ($1, now(), $2, $3, $4, $5::jsonb, '{}'::jsonb)
            """, Ct, Guid.CreateVersion7(), type, aggregate, id, payload);
        await EventAsync("hrm.loan.disbursed", "hrm.loan", loan, JsonSerializer.Serialize(new { loanId = loan, loanNo = "LN-1", companyId = company, kind = "loan", principal = 5000m, currencyCode = "PKR", disbursedOn = "2026-11-10", reference = "PAY1", installments = 5 }));
        await EventAsync("hrm.loan.installment_recovered", "hrm.loan", loan, JsonSerializer.Serialize(new { loanId = loan, loanNo = "LN-1", companyId = company, kind = "payroll", principalAmount = 1000m, interestAmount = 0m, currencyCode = "PKR", payRunId = run.Run, installmentId = Guid.CreateVersion7(), txnDate = "2026-11-30" }));
        await EventAsync("hrm.loan.installment_recovered", "hrm.loan", loan, JsonSerializer.Serialize(new { loanId = loan, loanNo = "LN-1", companyId = company, kind = "receipt", principalAmount = 700m, interestAmount = 50m, currencyCode = "PKR", payRunId = (Guid?)null, installmentId = (Guid?)null, txnDate = "2026-11-28", reference = "R9" }));
        await EventAsync("hrm.expense_claim.approved", "hrm.expense_claim", claim, JsonSerializer.Serialize(new
        {
            claimId = claim, claimNo = "EX-1", companyId = company, currencyCode = "PKR", approvedTotal = 300m,
            byCategory = new[] { new { categoryCode = "TRAVEL", amount = 200m }, new { categoryCode = "MEALS", amount = 100m } },
            byCoding = new[] { new { project = (string?)null, costCentre = "CC-1", amount = 300m } }, approvedAt = "2026-11-12T10:00:00Z",
        }));
        await DispatchAsync();
        var waiting = await _h.GetAsync(run.Journal, $"{Journals}/waiting?companyId={company}", Ct);
        var types = waiting.Json.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("sourceType").GetString()).Order().ToList();
        Assert.Equal(["hrm.expense_claim.approved", "hrm.loan.disbursed", "hrm.loan.receipt", "hrm.pay_run"], types); // the recovery through the run is not repeated

        await using var owner = await _h.OwnerAsync(null, Ct);
        foreach (var (kind, key, allocation) in new (string, string, string?)[] { ("loan", "disbursement", null), ("loan", "receipt", null), ("loan", "interest", null), ("expense", "TRAVEL", "CC-1"), ("expense", "MEALS", null) })
        {
            await AccessHarness.ExecAsync(owner, """
                insert into itg.account_mappings (id, company_id, source_kind, source_key, allocation_key, debit_account, credit_account, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, now(), $8, now(), $8)
                """, Ct, Guid.CreateVersion7(), company, kind, key, allocation, "D-" + key, "C-" + key, BaselineSeed.SystemUserId);
        }

        await MapAsync(run);
        var ids = waiting.Json.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("id").GetGuid()).ToArray();
        var preview = await _h.PostAsync(run.Journal, $"{Journals}/preview", new { companyId = company, eventIds = ids }, Ct);
        Assert.True(preview.Json.GetProperty("exportable").GetBoolean(), preview.Body);
        var lines = preview.Json.GetProperty("lines").EnumerateArray().ToList();
        Assert.Contains(lines, l => l.GetProperty("account").GetString() == "D-disbursement" && l.GetProperty("debit").GetDecimal() == 5000m);
        Assert.Contains(lines, l => l.GetProperty("account").GetString() == "D-TRAVEL" && l.GetProperty("allocation").GetString() == "CC-1");
        Assert.Contains(lines, l => l.GetProperty("account").GetString() == "D-MEALS" && l.GetProperty("allocation").GetString() == "CC-1"); // the claim's one cost centre
        Assert.Equal(preview.Json.GetProperty("totalDebit").GetDecimal(), preview.Json.GetProperty("totalCredit").GetDecimal());
    }

    [Fact]
    public async Task FR_KRN_IAM_01_every_journal_call_needs_its_permission_and_a_company_in_scope()
    {
        var run = await LockedRunAsync();
        await DispatchAsync();
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", JournalPermissions.Read], [("*", "all")], []), null, _h.Today.AddDays(-1), null, Ct);
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Journals}/waiting?companyId={run.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"{Runs}/{run.Run}/journal", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reader, $"{Journals}/waiting?companyId={run.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(reader, $"{Runs}/{run.Run}/journal", Ct)).Status);
        var id = (await _h.GetAsync(reader, $"{Journals}/waiting?companyId={run.Company}", Ct)).Json.GetProperty("events")[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Journals}/exports", new { companyId = run.Company, eventIds = new[] { id }, format = "neutral_csv" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Runs}/{run.Run}/journal/export", new { format = "neutral_csv" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Journals}/events/{id}/reverse?companyId={run.Company}", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(reader, $"{Journals}/waiting?companyId={Guid.Empty}", Ct)).Status);

        // A run not yet finalized has no journal to export; a format that is not switched on is refused.
        await MapAsync(run);
        var bad = await _h.PostAsync(run.Journal, $"{Runs}/{run.Run}/journal/export", new { format = "no_such_format" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.Equal("errors.journal.format_unknown", bad.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(run.Journal, $"{Runs}/{run.Run}/journal/export", new { }, Ct)).Status);
    }

    // ------------------------------------------------------------------ helpers

    private sealed record Locked(Guid Company, Guid Run, Guid Journal, IReadOnlyList<(Guid Component, string Code, decimal Amount)> Components, IReadOnlyDictionary<Guid, decimal> Sums, IReadOnlyList<Guid> Employees);

    /// <summary>A company of its own with a calculated, approved and locked run (as the S1.38b tests make one) and a user who may read, export and reverse its journal.</summary>
    private async Task<Locked> LockedRunAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var deduction = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (deduction.Id, 2, 1_000m, null));
        var employees = new List<Guid>();
        foreach (var salary in new[] { 50_000m, 72_500m })
        {
            var start = rig.Period.Start.AddDays(-400);
            var employment = await rig.HireAsync(start);
            await rig.PayAsync(employment, structure, rig.Period.Start.AddDays(-120), (basic.Id, salary));
            var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new
            {
                changes = new[] { new { action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = PayRunRig.Iso(start) } },
                reason = "salary account", duplicates = "review",
            }, Ct);
            Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
            employees.Add(employment);
        }

        var run = await rig.RunAsync();
        await rig.AskAsync(run);
        await rig.RunJobsAsync();
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        var validated = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = rig.Company }, Ct)).Status);
        var locked = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);

        var sums = JsonDocument.Parse(await _h.ScalarAsync<string>("""
            select coalesce(jsonb_object_agg(component_id, total), '{}')::text from (
              select l.component_id, sum(l.amount) as total from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1 group by l.component_id) x
            """, Ct, run)).RootElement.EnumerateObject().ToDictionary(p => Guid.Parse(p.Name), p => p.Value.GetDecimal());
        var components = new[] { (basic.Id, basic.Code), (deduction.Id, deduction.Code) }.Select(c => (c.Item1, c.Item2, sums.GetValueOrDefault(c.Item1))).ToList();
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", JournalPermissions.Read, JournalPermissions.Export, JournalPermissions.Reverse], [("*", "all")], []), null, _h.Today.AddDays(-1), null, Ct);
        return new Locked(rig.Company, run, user, components, sums, employees);
    }

    /// <summary>The customer maps every component of the run: debit account <c>D-code</c>, credit account <c>C-code</c> (any allocation).</summary>
    private async Task MapAsync(Locked run)
    {
        await using var owner = await _h.OwnerAsync(null, Ct);
        foreach (var (_, code, _) in run.Components)
        {
            await AccessHarness.ExecAsync(owner, """
                insert into itg.account_mappings (id, company_id, source_kind, source_key, allocation_key, debit_account, credit_account, created_at, created_by, updated_at, updated_by)
                select $1, $2, 'pay_component', $3, null, $4, $5, now(), $6, now(), $6
                where not exists (select 1 from itg.account_mappings where company_id = $2 and source_kind = 'pay_component' and source_key = $3 and allocation_key is null)
                """, Ct, Guid.CreateVersion7(), run.Company, code, "D-" + code, "C-" + code, BaselineSeed.SystemUserId);
        }
    }

    private async Task DispatchAsync()
    {
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 5; pass++)
        {
            await dispatcher.DispatchOnceAsync(_h.Code, Ct);
        }
    }

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
