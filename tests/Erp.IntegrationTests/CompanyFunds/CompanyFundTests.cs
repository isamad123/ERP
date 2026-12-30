using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.CompanyFunds;

/// <summary>
/// Slice S1.54 part d, gap G10 (CR-126 S1.54d detail b; FR-HRM-PAY-20, -21, FR-XM-05, FR-XM-32, D-43) through the API and PostgreSQL: the company's finance enters a fund's
/// base for a financial year with its source and proof; nothing is worked out until a second person approves it; the approval records the liability, the shares by region
/// (an allocation table), who is eligible and the distribution; an admin's new rate table version changes the next calculation; the lock raises the accounting event of
/// the posting stub (never a ledger) and freezes the year; a reversal voids the event and lets a new year be entered. No employee is ever charged.
/// <para><b>Every table, rule and number here is FICTIONAL and for tests only</b> (codes <c>test.*</c>, <c>test_*</c>, regions <c>TA</c>/<c>TB</c>); none stands for any
/// law (AS-4). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CompanyFundTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly string[] BaseKinds = ["test_profit", "test_income"];
    private static readonly string[] WageFlags = ["test_wage"];
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => PayRunRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<Guid> UploadAsync(Guid user, Guid company)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var form = new MultipartFormDataContent { { new StringContent("hrm.company_contributions"), "OwnerType" }, { new StringContent(company.ToString()), "OwnerId" }, { new StringContent("true"), "IsSensitive" } };
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes("%PDF-1.7\nTEST audited accounts " + Guid.NewGuid() + "\n"));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "File", "accounts.pdf");
        using var response = await client.PostAsync(new Uri("/api/doc/attachments", UriKind.Relative), form, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
    }

    private async Task<Guid> LocationAsync(PayRunRig pay, string region)
    {
        var id = (Guid)(await _h.RowAsync("org.locations", pay.Company, new Dictionary<string, object?> { ["branch_id"] = pay.Place.Branch }, Ct))["id"]!;
        await _h.ExecAsync("update org.locations set region_code = $2, row_version = row_version + 1 where id = $1", Ct, id, region);
        return id;
    }

    /// <summary>A TEST ONLY table version of the company from the date (ending a version of the code in force then), written whole in one transaction.</summary>
    private async Task TableAsync(Guid company, string code, string kind, DateOnly from, params (decimal? Fixed, decimal? Rate, string? Key)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, "update hrm.statutory_tables set valid_to = $3, row_version = row_version + 1 where code = $1 and company_id = $2 and valid_from < $3 and (valid_to is null or valid_to > $3)", Ct, code, company, from);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $4, '{"en": "TEST ONLY fictional fund table"}'::jsonb, $5, now(), $1, now(), $1)
            """, Ct, id, code, company, kind, from);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, fixed_amount, rate, key, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Fixed, row.Rate, row.Key);
        }

        await tx.CommitAsync(Ct);
    }

    private async Task RefusedAsync(string constraint, string sql, params object?[] values)
    {
        var e = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));
        Assert.Equal(constraint, e.ConstraintName);
    }

    [Fact]
    public async Task FR_HRM_PAY_20_FR_XM_32_G10_a_fund_year_is_approved_by_a_second_person_worked_out_from_tables_locked_with_its_accounting_event_and_reversed()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var fund = "test_fund_" + Guid.NewGuid().ToString("N")[..6];
        var start = new DateOnly(rig.Today.Year - 2, 7, 1);
        var end = start.AddYears(1).AddDays(-1);
        var tables = "test.fund_" + Guid.NewGuid().ToString("N")[..6];
        await TableAsync(rig.Company, tables + "_rate", "rate", start.AddYears(-1), (null, 0.05m, null));
        await TableAsync(rig.Company, tables + "_alloc", "rate", start.AddYears(-1), (null, 0.6m, "TA"), (null, 0.4m, "TB"));
        await TableAsync(rig.Company, tables + "_cap", "ceiling", start.AddYears(-1), (150_000m, null, null));
        var policy = new
        {
            baseKinds = BaseKinds,
            tableDate = "period_end",
            rateTable = tables + "_rate",
            allocationTable = tables + "_alloc",
            workers = new { rule = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = Permanent } } }, wageFlags = WageFlags, minimumServiceDays = 90 },
            distribution = new { method = "equal", capTable = tables + "_cap" },
            rounding = new { unit = 1, mode = "half_up" },
        };
        await _h.ActivePolicyAsync(rig.Hr, rig.Company, "company_fund", policy, start.AddYears(-1), Ct, fund);

        // Three people of the year: two the whole year (TA and TB), one hired 30 days before the year's end (too short).
        var (ta, tb) = (await LocationAsync(rig, "TA"), await LocationAsync(rig, "TB"));
        var first = await rig.HireAsync(start.AddDays(-10), ta);
        var second = await rig.HireAsync(start.AddDays(-10), tb);
        var late = await rig.HireAsync(end.AddDays(-29), ta);

        var finance = await _h.UserAsync(Ct, null, "finance_approver");
        var checker = await _h.UserAsync(Ct, null, "finance_approver");
        var plain = await _h.UserAsync(Ct, null, "employee");
        var proof = await UploadAsync(finance, rig.Company);
        object Base(decimal amount, string kind = "test_profit", Guid[]? files = null, string? code = null) => new
        {
            companyId = rig.Company, fundCode = code ?? fund, periodStart = Iso(start), periodEnd = Iso(end), baseKind = kind, baseAmount = amount, currencyCode = "PKR",
            baseSource = "TEST audited accounts", fileIds = files ?? [proof],
        };

        // The base: the permission, a kind of the policy, proof, a policy of that code; one year per fund and start.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, "/api/hrm/company-funds", Base(1m), Ct)).Status);
        Assert.Equal("errors.hrm.pay.fund.base_kind_invalid", (await _h.PostAsync(finance, "/api/hrm/company-funds", Base(1m, "test_other"), Ct)).Json.GetProperty("errors").GetProperty("baseKind")[0].GetString());
        Assert.Equal("errors.hrm.pay.fund.proof_required", (await _h.PostAsync(finance, "/api/hrm/company-funds", Base(1m, files: []), Ct)).Json.GetProperty("errors").GetProperty("fileIds")[0].GetString());
        Assert.Equal("errors.hrm.pay.fund.no_policy", (await _h.PostAsync(finance, "/api/hrm/company-funds", Base(1m, code: "test_none"), Ct)).Json.GetProperty("title").GetString());
        var draft = await _h.PostAsync(finance, "/api/hrm/company-funds", Base(9_000_000m), Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var id = draft.Json.GetProperty("row").GetProperty("id").GetGuid();
        Assert.Equal("errors.hrm.pay.fund.exists", (await _h.PostAsync(finance, "/api/hrm/company-funds", Base(1m), Ct)).Json.GetProperty("title").GetString());
        var changed = await _h.PutAsync(finance, $"/api/hrm/company-funds/{id}", Base(10_000_000m), Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.True(await _h.ScalarAsync<bool>("select liability is null from hrm.company_contributions where id = $1", Ct, id)); // nothing is worked out before the approval

        // Nobody approves a base they entered (FR-XM-32); the second person does, and the year is worked out. TEST ONLY by hand: 10,000,000 x 0.05 = 500,000;
        // TA 0.6 = 300,000, TB 0.4 = 200,000; two eligible (the late joiner served 30 days, under 90), equal shares capped at 150,000: 300,000 out, 200,000 left.
        Assert.Equal("errors.hrm.pay.fund.own_base", (await _h.PostAsync(finance, $"/api/hrm/company-funds/{id}/approve", new { }, Ct)).Json.GetProperty("title").GetString());
        var elsewhere = await _h.UserAsync(Ct, null, "finance_approver"); // whoever entered it, by the sign-in of another employment (R-3954)
        await _h.OnePersonAsync(finance, elsewhere, Ct);
        Assert.Equal("errors.hrm.pay.fund.own_base", (await _h.PostAsync(elsewhere, $"/api/hrm/company-funds/{id}/approve", new { }, Ct)).Json.GetProperty("title").GetString());
        var approved = await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/approve", new { }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var row = approved.Json.GetProperty("row");
        Assert.Equal("approved", row.GetProperty("status").GetString());
        Assert.Equal("500000.00", row.GetProperty("liability").GetString());
        Assert.Equal("300000.00", row.GetProperty("distributed").GetString());
        Assert.Equal("200000.00", row.GetProperty("undistributed").GetString());
        Assert.Equal(2, row.GetProperty("eligibleWorkers").GetInt32());
        Assert.Equal(["TA:300000.00", "TB:200000.00"], approved.Json.GetProperty("shares").EnumerateArray().Select(s => s.GetProperty("region").GetString() + ":" + s.GetProperty("amount").GetString()));
        Assert.Contains(approved.Json.GetProperty("steps").EnumerateArray(), s => s.GetString()!.StartsWith("liability: 0.05", StringComparison.Ordinal));

        // The worker list: the late joiner not eligible by service; shares with the salary class only; no employee is ever charged (no pay line, no input).
        var workers = await _h.GetAsync(checker, $"/api/hrm/company-funds/{id}/workers", Ct);
        Assert.True(workers.Status == HttpStatusCode.OK, workers.Body);
        var list = workers.Json.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, list.Count);
        Assert.Equal("service", list.Single(w => w.GetProperty("employmentId").GetGuid() == late).GetProperty("reason").GetString());
        Assert.Equal("150000.00", list.Single(w => w.GetProperty("employmentId").GetGuid() == first).GetProperty("share").GetString());
        Assert.Equal("TB", list.Single(w => w.GetProperty("employmentId").GetGuid() == second).GetProperty("region").GetString());
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where employment_id = any($1)", Ct, new[] { first, second, late }));
        var hidden = await _h.UserAsync(Ct);
        await _h.AssignAsync(hidden, await _h.RoleAsync(Ct, ["hrm.company_contribution_workers.read", "hrm.company_contributions.read"], [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        var masked = await _h.GetAsync(hidden, $"/api/hrm/company-funds/{id}/workers", Ct);
        Assert.True(masked.Status == HttpStatusCode.OK, masked.Body);
        Assert.Equal(JsonValueKind.Null, masked.Json.GetProperty("items")[0].GetProperty("share").ValueKind);

        // The base never changes once approved (database rule), and nothing is deleted.
        await RefusedAsync("ck_company_contributions_rules", "update hrm.company_contributions set base_amount = 1 where id = $1", id);
        await RefusedAsync("ck_company_contributions_rules", "delete from hrm.company_contributions where id = $1", id);

        // An admin's new rate table version (0.04) from the year's last day; the approver works the year out again: 400,000; TA 240,000, TB 160,000; 300,000 out,
        // 100,000 left.
        await TableAsync(rig.Company, tables + "_rate", "rate", end, (null, 0.04m, null));
        var again = await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/recalculate", new { }, Ct);
        Assert.True(again.Status == HttpStatusCode.OK, again.Body);
        Assert.Equal("400000.00", again.Json.GetProperty("row").GetProperty("liability").GetString());
        Assert.Equal("100000.00", again.Json.GetProperty("row").GetProperty("undistributed").GetString());

        // The lock raises the accounting event (one liability fact per region, never a ledger table) and freezes the year and its lines.
        var locked = await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/lock", new { }, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        var eventId = locked.Json.GetProperty("row").GetProperty("accountingEventId").GetGuid();
        Assert.Equal("hrm.company_contributions", await _h.ScalarAsync<string>("select source_type from itg.accounting_events where id = $1", Ct, eventId));
        var lines = await _h.ScalarAsync<string>("select lines::text from itg.accounting_events where id = $1", Ct, eventId);
        Assert.True(lines.Contains("liability", StringComparison.Ordinal) && lines.Contains(fund, StringComparison.Ordinal) && lines.Contains("TA", StringComparison.Ordinal), lines);
        await RefusedAsync("ck_company_contributions_rules", "update hrm.company_contributions set liability = 1 where id = $1", id);
        await RefusedAsync("ck_company_contribution_lines_frozen", "update hrm.company_contribution_shares set amount = 1 where contribution_id = $1", id);
        await RefusedAsync("ck_company_contribution_lines_frozen", "delete from hrm.company_contribution_workers where contribution_id = $1", id);
        Assert.Equal("errors.hrm.pay.fund.not_approved", (await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/recalculate", new { }, Ct)).Json.GetProperty("title").GetString());

        // The payable report: one row per region of the locked year.
        var payable = await _h.GetAsync(checker, $"/api/hrm/company-funds/payable?companyId={rig.Company}", Ct);
        Assert.True(payable.Status == HttpStatusCode.OK, payable.Body);
        Assert.Equal(["TA:240000.00", "TB:160000.00"], payable.Json.GetProperty("items").EnumerateArray().Where(p => p.GetProperty("id").GetGuid() == id)
            .Select(p => p.GetProperty("region").GetString() + ":" + p.GetProperty("amount").GetString()));

        // The eligible-worker list (with its shares: the distribution file) and the payable report are exported as the requester through the export centre; the amounts
        // are in the file only for a person with the salary class, and the export of the shares is access-logged.
        await _h.AssignAsync(checker, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        async Task<string> ExportAsync(Guid user, string source, object query, string[] columns)
        {
            var asked = await _h.PostAsync(user, "/api/itg/exports", new
            {
                source, query, format = "csv", companyId = rig.Company, language = "en", reason = "TEST fund year review (amounts are in the file)",
                columns = columns.Select(c => new { field = c, label = c }).ToArray(),
            }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            var exportId = asked.Json.GetProperty("id").GetGuid();
            await using (var job = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
            {
                await job.RunUntilIdleAsync(job.Worker(extra: s => DocumentTestServices.Register(s, _h.FilesRoot)), Ct);
            }

            Assert.Equal("done", (await _h.GetAsync(user, $"/api/itg/exports/{exportId}", Ct)).Json.GetProperty("status").GetString());
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
            using var file = await client.GetAsync(new Uri($"/api/itg/exports/{exportId}/download", UriKind.Relative), Ct);
            return Encoding.UTF8.GetString(await file.Content.ReadAsByteArrayAsync(Ct));
        }

        var workerFile = await ExportAsync(checker, "hrm.company_fund_workers", new { id = id.ToString() }, ["employeeNo", "region", "serviceDays", "eligible", "reason", "share"]);
        Assert.Contains("150000", workerFile, StringComparison.Ordinal);
        Assert.Contains("service", workerFile, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where action = 'export' and entity_type = 'hrm.company_fund_workers'", Ct) > 0, "the export of the shares is access-logged");
        var payableFile = await ExportAsync(checker, "hrm.company_fund_payable", new { companyId = rig.Company.ToString() }, ["fundCode", "region", "amount", "liability"]);
        Assert.Contains("240000", payableFile, StringComparison.Ordinal);
        Assert.Contains("160000", payableFile, StringComparison.Ordinal);
        await _h.AssignAsync(hidden, await _h.RoleAsync(Ct, ["itg.exports.run"], [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        Assert.DoesNotContain("150000", await ExportAsync(hidden, "hrm.company_fund_workers", new { id = id.ToString() }, ["employeeNo", "region", "share"]), StringComparison.Ordinal);

        // A reversal needs a reason; the event not yet exported is voided (its next version has no facts); a new year can then be entered.
        Assert.Equal("errors.hrm.pay.fund.reason_required", (await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/reverse", new { reason = "" }, Ct)).Json.GetProperty("errors").GetProperty("reason")[0].GetString());
        var reversed = await _h.PostAsync(checker, $"/api/hrm/company-funds/{id}/reverse", new { reason = "TEST restated accounts" }, Ct);
        Assert.True(reversed.Status == HttpStatusCode.OK, reversed.Body);
        Assert.Equal("reversed", reversed.Json.GetProperty("row").GetProperty("status").GetString());
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from itg.accounting_events where source_id = $1", Ct, id));
        Assert.Equal("[]", await _h.ScalarAsync<string>("select (lines -> 'facts')::text from itg.accounting_events where source_id = $1 order by posting_version desc limit 1", Ct, id));
        var next = await _h.PostAsync(finance, "/api/hrm/company-funds", Base(8_000_000m), Ct);
        Assert.True(next.Status == HttpStatusCode.Created, next.Body);

        // Below the threshold nothing is due: an admin's new policy version from the next year adds a TEST threshold table of 9,000,000; that year's base is below it.
        await TableAsync(rig.Company, tables + "_threshold", "ceiling", start.AddYears(-1), (9_000_000m, null, null));
        var policyId = await _h.ScalarAsync<Guid>("select id from hrm.policies where company_id = $1 and code = $2", Ct, rig.Company, fund);
        var version = await _h.PostAsync(rig.Hr, $"/api/hrm/policies/{policyId}/versions", new { parameters = new Dictionary<string, object?>
        {
            ["baseKinds"] = BaseKinds, ["tableDate"] = "period_end", ["rateTable"] = tables + "_rate", ["allocationTable"] = tables + "_alloc",
            ["threshold"] = new { table = tables + "_threshold", comparison = "below" }, ["rounding"] = new { unit = 1, mode = "half_up" },
        } }, Ct);
        Assert.True(version.Status == HttpStatusCode.Created, version.Body);
        var laterStart = start.AddYears(1);
        var activated = await _h.PostAsync(rig.Hr, $"/api/hrm/policy-versions/{version.Json.GetProperty("id").GetGuid()}/activate", new { effectiveFrom = Iso(laterStart), rowVersion = version.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
        var later = await _h.PostAsync(finance, "/api/hrm/company-funds", new
        {
            companyId = rig.Company, fundCode = fund, periodStart = Iso(laterStart), periodEnd = Iso(laterStart.AddYears(1).AddDays(-1)), baseKind = "test_income", baseAmount = 8_000_000m,
            currencyCode = "PKR", baseSource = "TEST return", fileIds = new[] { proof },
        }, Ct);
        Assert.True(later.Status == HttpStatusCode.Created, later.Body);
        var nothing = await _h.PostAsync(checker, $"/api/hrm/company-funds/{later.Json.GetProperty("row").GetProperty("id").GetGuid()}/approve", new { }, Ct);
        Assert.True(nothing.Status == HttpStatusCode.OK, nothing.Body);
        Assert.Equal("0.00", nothing.Json.GetProperty("row").GetProperty("liability").GetString());

        // Reading needs the permission.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"/api/hrm/company-funds?companyId={rig.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(checker, $"/api/hrm/company-funds?companyId={rig.Company}", Ct)).Status);
    }
}
