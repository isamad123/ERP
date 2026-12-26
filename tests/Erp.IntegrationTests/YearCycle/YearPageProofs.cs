using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Load;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>A figure made wrong in the database and put right again, and what the product's tie-out page must then say: the line, its word, the gap and where to look.</summary>
internal sealed record PageProof(string Name, string Line, string? Key, string Status, decimal Difference, string? Place, string Break, string Undo, params object[] Values);

/// <summary>
/// Slice S1.83g (FR-KRN-QAS-02): each book the tie-out page reads is made wrong once on the simulated company, and the page names it. The change is committed (the page reads through the product's own
/// connections) with the database's own rules switched off for that connection only, and taken back before the next one.
/// </summary>
internal static class YearPageProofs
{
    private static readonly DateOnly August = YearScript.Day(2031, 8, 1);

    private const string Result = "(select x.id from hrm.pay_results x join hrm.pay_runs r on r.id = x.pay_run_id join hrm.pay_periods p on p.id = x.pay_period_id where x.employment_id = $1 and p.start_date = '2031-08-01' and r.kind = 'regular')";

    private const string RunEvent = "(select e.id from itg.accounting_events e where e.source_type = 'hrm.pay_run' and e.event_date = '2031-08-31' and e.source_id = (select pay_run_id from hrm.pay_results where id = " + Result + "))";

    private static string Fact(string key, string by) =>
        $"update itg.accounting_events e set lines = jsonb_set(e.lines, '{{facts}}', (select jsonb_agg(case when f ->> 'key' = {key} and n = (select min(m) from jsonb_array_elements(e.lines -> 'facts') with ordinality g(h, m) where h ->> 'key' = {key}) "
        + $"then jsonb_set(f, '{{amount}}', to_jsonb(((f ->> 'amount')::numeric {by})::text)) else f end order by n) from jsonb_array_elements(e.lines -> 'facts') with ordinality t(f, n))) where e.id = {RunEvent}";

    public static IReadOnlyList<PageProof> Of(YearCompany y)
    {
        Guid Who(string person) => y.People[person].Employment;
        var steady = Who("STEADY");
        var tax = y.Components[Parts.Tax].Code;
        const string OfSteady = "employment_id = $1";
        return
        [
            new("a journal that names a rupee more tax", "component", tax, "differs", 1m, "run", Fact("$2", "+ 1"), Fact("$2", "- 1"), steady, tax),
            new("the same, as the net of the journal", "net_journal", null, "differs", 1m, "run", Fact("$2", "+ 1"), Fact("$2", "- 1"), steady, tax),
            new("a payroll the journal has not heard of", "net_journal", null, "not_finished", 0m, "run", $"update itg.accounting_events set source_type = 'test.away', source_id = '00000000-0000-0000-0000-0000000000aa' where id = {RunEvent}",
                "update itg.accounting_events set source_type = 'hrm.pay_run', source_id = (select pay_run_id from hrm.pay_results where id = " + Result + ") where source_type = 'test.away'", steady),
            new("somebody paid a hundred too much", "net_paid", null, "differs", 100m, "STEADY", $"update hrm.payment_lines set amount = amount + 100 where result_id = {Result}", $"update hrm.payment_lines set amount = amount - 100 where result_id = {Result}", steady),
            new("the same, as the total of the batch", "payment_batches", null, "differs", 100m, "batch", $"update hrm.payment_lines set amount = amount + 100 where result_id = {Result}", $"update hrm.payment_lines set amount = amount - 100 where result_id = {Result}", steady),
            new("a payment the bank refused", "net_paid", null, "not_finished", 0m, "STEADY", $"update hrm.payment_lines set status = 'failed' where result_id = {Result}", $"update hrm.payment_lines set status = 'paid' where result_id = {Result}", steady),
            new("an installment with five more interest", "loans_taken_back", null, "differs", 5m, "STEADY",
                "update hrm.loan_installments set interest_amount = interest_amount + 5 where pay_result_line_id in (select id from hrm.pay_result_lines where result_id = " + Result + ")",
                "update hrm.loan_installments set interest_amount = interest_amount - 5 where pay_result_line_id in (select id from hrm.pay_result_lines where result_id = " + Result + ")", steady),
            new("a fund entry of seven more", "fund_contributions", null, "differs", 7m, "STEADY", FundEntry("+ 7"), FundEntry("- 7"), steady),
            new("five that left the fund and the journal has not heard of", "fund_moved_out", null, "not_finished", 5m, null,
                "insert into hrm.provident_fund_ledger (id, company_id, account_id, entry_date, kind, amount, source_type, source_id, created_at, created_by) select '00000000-0000-0000-0000-0000000000bb', company_id, id, '2031-08-20', 'transfer_out', -5, 'test.away', gen_random_uuid(), now(), created_by from hrm.provident_fund_accounts where " + OfSteady,
                "delete from hrm.provident_fund_ledger where id = '00000000-0000-0000-0000-0000000000bb' and account_id in (select id from hrm.provident_fund_accounts where " + OfSteady + ")", steady),
            new("three more set aside than the journal knows", "set_aside", "gratuity", "differs", 3m, null,
                "update hrm.liability_accruals set movement = movement + 3 where " + OfSteady + " and kind = 'gratuity' and pay_period_id = (select pay_period_id from hrm.pay_results where id = " + Result + ") and reverses_accrual_id is null",
                "update hrm.liability_accruals set movement = movement - 3 where " + OfSteady + " and kind = 'gratuity' and pay_period_id = (select pay_period_id from hrm.pay_results where id = " + Result + ") and reverses_accrual_id is null", steady),
            new("a day of leave taken off the books", "leave_taken", "ANNUAL", "differs", 1m, "LEAVE", "update hrm.leave_ledger set quantity = quantity + 1 where " + OfSteady + " and kind = 'usage' and entry_date = '2031-08-11'",
                "update hrm.leave_ledger set quantity = quantity - 1 where " + OfSteady + " and kind = 'usage' and entry_date = '2031-08-11'", Who("LEAVE")),
        ];
    }

    private static string FundEntry(string by) =>
        $"update hrm.provident_fund_ledger l set amount = amount {by} from hrm.provident_fund_accounts a where a.id = l.account_id and a.employment_id = $1 and l.kind = 'employee_contribution' and l.entry_date between '2031-08-01' and '2031-08-31'";

    public static async Task HoldAsync(TenancyFixture fx, YearCompany y)
    {
        var intact = await AskAsync(y);
        Assert.Equal("agrees", intact.GetProperty("status").GetString());
        foreach (var proof in Of(y))
        {
            await RunAsync(fx, y, proof.Break, proof);
            var said = await AskAsync(y);
            await RunAsync(fx, y, proof.Undo, proof);
            var line = Assert.Single(said.GetProperty("lines").EnumerateArray(), l => l.GetProperty("code").GetString() == proof.Line && l.GetProperty("key").GetString() == proof.Key);
            Assert.True(line.GetProperty("status").GetString() == proof.Status && (proof.Difference == 0m || decimal.Parse(line.GetProperty("difference").GetString()!, System.Globalization.CultureInfo.InvariantCulture) == proof.Difference), $"{proof.Name}: {line}");
            Assert.Equal(proof.Status, said.GetProperty("status").GetString());
            var place = line.GetProperty("places").EnumerateArray().Select(p => p.GetProperty("label").GetString()).ToList();
            if (proof.Place is null)
            {
                Assert.Empty(place); // the journal knows no person and no run of it
                continue;
            }

            var label = Assert.Single(place);
            Assert.False(string.IsNullOrWhiteSpace(label));
            if (y.People.TryGetValue(proof.Place, out var person))
            {
                Assert.Equal(await y.Harness.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", TestContext.Current.CancellationToken, person.Employment), label);
            }
        }

        Assert.Equal(intact.ToString(), (await AskAsync(y)).ToString()); // every change was taken back
    }

    public static async Task<JsonElement> AskAsync(YearCompany y, Guid? user = null)
    {
        var answer = await y.Harness.GetAsync(user ?? y.Hr, $"/api/hrm/payroll-tie-out?companyId={y.Company}&month={August:yyyy-MM}", TestContext.Current.CancellationToken);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    /// <summary>R-2383: without the right to every payslip of the company there is no figure at all, without the permission no answer, and every look is in the access log.</summary>
    public static async Task OnlyForWhoSeesEverythingAsync(YearCompany y)
    {
        var ct = TestContext.Current.CancellationToken;
        var h = y.Harness;
        async Task<Guid> ReaderAsync(string scope, string salary)
        {
            var user = await h.UserAsync(ct);
            await h.AssignAsync(user, await h.RoleAsync(ct, ["hrm.pay_reports.read", "hrm.pay_runs.read", "hrm.pay_results.read"], [("hrm.pay_runs", "all"), ("*", scope)], [("*", "class:salary", salary)]), null, y.Pay.Today.AddDays(-1), null, ct);
            return user;
        }

        var before = await h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1", ct, y.Company);
        foreach (var user in new[] { await ReaderAsync("own", "editable"), await ReaderAsync("all", "hidden") })
        {
            var said = await AskAsync(y, user);
            Assert.True(said.GetProperty("hidden").GetBoolean());
            Assert.Empty(said.GetProperty("lines").EnumerateArray());
        }

        Assert.Equal(before, await h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1", ct, y.Company));
        var reader = await ReaderAsync("all", "read_only");
        Assert.Equal("agrees", (await AskAsync(y, reader)).GetProperty("status").GetString());
        Assert.Equal(before + 1, await h.ScalarAsync<long>("select count(*) from aud.access_log where entity_type = 'hrm.pay_results' and entity_id = $1", ct, y.Company));
        var address = $"/api/hrm/payroll-tie-out?companyId={y.Company}&month=";
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync(await h.UserAsync(ct), address + "2031-08", ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync(reader, address + "2031-13", ct)).Status);
        var none = await h.GetAsync(reader, address + "2029-01", ct); // before anybody was paid
        Assert.Equal("nothing", none.Json.GetProperty("status").GetString());
    }

    /// <summary>R-2388: the exported file holds every line and book of the page with the same figures.</summary>
    public static async Task TheFileSaysTheSameAsync(TenancyFixture fx, YearCompany y)
    {
        string[] columns = ["line", "key", "source", "amount", "difference", "status"];
        var page = (await AskAsync(y)).GetProperty("lines").EnumerateArray().SelectMany(l => l.GetProperty("figures").EnumerateArray().Select(f =>
            (l.GetProperty("code").GetString()!, l.GetProperty("key").GetString() ?? string.Empty, f.GetProperty("source").GetString()!, Number(f.GetProperty("amount").GetString()!), l.GetProperty("status").GetString()!))).ToList();
        var file = (await FileAsync(fx, y, y.Hr, columns)).Select(l => l.TrimEnd('\r').Split(',')).SkipWhile(c => c[0].Trim('\uFEFF') != "line").Skip(1).Where(c => c.Length == columns.Length) // the watermark stands above or below the rows
            .Select(c => (c[0], c[1], c[2], Number(c[3]), c[5])).ToList();
        Assert.Equal(page.Order(), file.Order());
    }

    private static decimal Number(string text) => decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<string[]> FileAsync(TenancyFixture fx, YearCompany y, Guid user, string[] columns)
    {
        var ct = TestContext.Current.CancellationToken;
        var h = y.Harness;
        var asked = await h.PostAsync(user, "/api/itg/exports", new
        {
            source = "hrm.rpt_pay_tie_out", query = new { companyId = y.Company, month = "2031-08" }, format = "csv", companyId = y.Company, language = "en", reason = "TEST month closed",
            columns = columns.Select(c => new { field = c, label = c }).ToArray(),
        }, ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var id = asked.Json.GetProperty("id").GetGuid();
        await using (var jobs = await JobRig.ForExistingAsync(fx, h.Code, h.Clock, ct))
        {
            await jobs.RunUntilIdleAsync(jobs.Worker(extra: s => DocumentTestServices.Register(s, h.FilesRoot)), ct);
        }

        var state = await h.GetAsync(user, $"/api/itg/exports/{id}", ct);
        Assert.True(state.Json.GetProperty("status").GetString() == "done", state.Body);
        using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(user));
        using var file = await client.GetAsync(new Uri($"/api/itg/exports/{id}/download", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        return (await file.Content.ReadAsStringAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task RunAsync(TenancyFixture fx, YearCompany y, string sql, PageProof proof)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var c = await LoadGenerator.AdministratorAsync(fx, y.Harness.Code);
        await using var tx = await c.BeginTransactionAsync(ct);
        await using (var off = new NpgsqlCommand("set local session_replication_role = replica", c))
        {
            await off.ExecuteNonQueryAsync(ct);
        }

#pragma warning disable CA2100 // fixed test SQL
        await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
        foreach (var value in proof.Values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        Assert.True(await command.ExecuteNonQueryAsync(ct) > 0, $"\"{proof.Name}\" changed no row");
        await tx.CommitAsync(ct);
    }
}
