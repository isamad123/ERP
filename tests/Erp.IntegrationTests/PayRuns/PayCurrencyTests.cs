using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Pay agreed in another currency (slice S1.75b; FR-HRM-PAY-37, R-2064 to R-2066, R-2057) through the real API, access engine, maker-checker, calculation job and PostgreSQL: the rate
/// of a pay period is asked for by one person and approved by another (FR-XM-32), converts the recurring pay, is frozen in the snapshot, is corrected only before a run is locked
/// (FR-XM-05), and never touches money of a statutory base. Every rate here is a TEST figure.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayCurrencyTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Stage(PayRunRig Rig, string Own, string Foreign, Guid Maker, Guid Checker);

    /// <summary>A company with a pay group in its own currency, another currency of the reference list, and the two people of a rate.</summary>
    private async Task<Stage> StageAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var own = await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, rig.Group);
        var foreign = await _h.ScalarAsync<string>("select code::text from ref.currencies where code <> $1 order by code limit 1", Ct, own);
        await _h.ExecAsync("update ref.currencies set decimals = 2 where code = $1", Ct, own);
        string[] rights = ["hrm.pay_period_rates.read", "hrm.pay_period_rates.manage", "hrm.pay_period_rates.approve"];
        var (maker, checker) = (await _h.UserAsync(Ct), await _h.UserAsync(Ct));
        var role = await _h.RoleAsync(Ct, rights, [("*", "all")]);
        foreach (var user in new[] { maker, checker })
        {
            await _h.AssignAsync(user, role, null, rig.Today.AddDays(-1), null, Ct);
        }

        return new Stage(rig, own, foreign, maker, checker);
    }

    private static string Rates(Stage s) => $"/api/hrm/pay-periods/{s.Rig.Period.Id}/rates";

    private async Task<Guid> AskAsync(Stage s, decimal rate)
    {
        var asked = await _h.PostAsync(s.Maker, Rates(s), new { fromCurrency = s.Foreign, rate, rateDate = PayRunRig.Iso(s.Rig.Period.End), source = "TEST rate sheet", reason = "Month end" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        return asked.Json.GetProperty("requestId").GetGuid();
    }

    private Task<Answer> DecideAsync(Guid user, Guid request) => _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct);

    /// <summary>An employee whose whole pay is agreed in the foreign currency, with one component that counts for no statutory base (or for one).</summary>
    private async Task<(Guid Employment, string Code)> EmployeeAsync(Stage s, decimal amount, bool flagged = false, bool own = false)
    {
        var from = s.Rig.Period.Start.AddDays(-90);
        var component = await s.Rig.ComponentAsync("earning", 1, new { validFrom = PayRunRig.Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = flagged ? new Dictionary<string, bool> { ["taxable"] = true } : [] });
        var created = await _h.PostAsync(s.Rig.Manager, "/api/hrm/salary-structures", new { companyId = s.Rig.Company, code = PayRunRig.Code("S"), nameI18n = new { en = "Foreign pay", ur = "غیر ملکی تنخواہ" } }, Ct);
        var structure = created.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(s.Rig.Manager, $"/api/hrm/salary-structures/{structure}", new
        {
            rowVersion = created.Json.GetProperty("rowVersion").GetInt64(),
            components = new { validFrom = PayRunRig.Iso(from), items = new[] { new { componentId = component.Id, evaluationOrder = 1, isMandatory = false, currencyCode = own ? s.Own : s.Foreign } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var employment = await s.Rig.HireAsync(from);
        await s.Rig.PayAsync(employment, structure, from, (component.Id, amount));
        Assert.Equal(own ? s.Own : s.Foreign, await _h.ScalarAsync<string>("select currency_code::text from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        return (employment, component.Code);
    }

    private async Task CalculateAsync(Stage s, Guid run, string action = "calculate", object? body = null)
    {
        await _h.ExecAsync("update hrm.pay_periods set cut_off_date = least(cut_off_date, $1) where id = $2", Ct, s.Rig.Today.AddDays(-1), s.Rig.Period.Id);
        await s.Rig.AskAsync(run, action, body);
        await s.Rig.RunJobsAsync();
    }

    private Task<decimal> NetAsync(Guid run, Guid employment) => _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    [Fact]
    public async Task S175b_FR_HRM_PAY_37_FR_XM_32_a_rate_approved_by_a_second_person_converts_the_pay_is_frozen_in_the_snapshot_and_a_correction_needs_a_new_calculation()
    {
        var s = await StageAsync();
        var (abroad, code) = await EmployeeAsync(s, 1_000m);
        var (home, _) = await EmployeeAsync(s, 7_000m, own: true);
        var run = await s.Rig.RunAsync();

        // Without an approved rate: incomplete with the reason, never paid as if one were the other. The colleague's pay is not touched.
        await CalculateAsync(s, run);
        var summary = await s.Rig.SummaryAsync(run);
        Assert.Contains("errors.hrm.pay.calc.currency_rate_missing", summary.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, abroad));
        Assert.Equal(7_000m, await NetAsync(run, home));
        var homeBefore = (await s.Rig.HashesAsync(run))[home];

        // One asks, another approves: the one who asked never can, by the service and by the database.
        var need = await _h.GetAsync(s.Maker, Rates(s), Ct);
        var line = Assert.Single(need.Json.GetProperty("currencies").EnumerateArray());
        Assert.Equal((s.Foreign, true, JsonValueKind.Null), (line.GetProperty("currencyCode").GetString(), line.GetProperty("needed").GetBoolean(), line.GetProperty("current").ValueKind));
        var request = await AskAsync(s, 2.5m);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Checker, Rates(s), new { fromCurrency = s.Foreign, rate = 9m, rateDate = PayRunRig.Iso(s.Rig.Period.End), source = "TEST" }, Ct)).Status); // one waits already
        Assert.NotEqual(HttpStatusCode.OK, (await DecideAsync(s.Maker, request)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_period_rates where pay_period_id = $1", Ct, s.Rig.Period.Id));
        var approved = await DecideAsync(s.Checker, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        await RefusedAsync("ck_pay_period_rates_rules", "insert into hrm.pay_period_rates select (jsonb_populate_record(r, jsonb_build_object('id', gen_random_uuid(), 'superseded_at', null, 'approved_by', r.created_by))).* from hrm.pay_period_rates r where pay_period_id = $1", s.Rig.Period.Id);

        await CalculateAsync(s, run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true });
        Assert.Equal(2_500m, await NetAsync(run, abroad)); // 1,000.00 x 2.5
        Assert.Equal(7_000m, await NetAsync(run, home));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, abroad);
        var trace = await _h.GetAsync(s.Rig.Manager, $"/api/hrm/pay-results/{result}/trace", Ct);
        Assert.Contains("conversion", trace.Body, StringComparison.Ordinal);
        Assert.Contains($"{s.Foreign} 1000", trace.Body, StringComparison.Ordinal);
        Assert.Contains(code, trace.Body, StringComparison.Ordinal);
        Assert.Equal(homeBefore.Snapshot, (await s.Rig.HashesAsync(run))[home].Snapshot); // a snapshot without another currency has the same bytes

        // A correction approved after the calculation: the run says so and does not go on until it is calculated again with fresh facts.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(s.Checker, await AskAsync(s, 2.6m))).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_period_rates where pay_period_id = $1 and superseded_at is null and rate = 2.6", Ct, s.Rig.Period.Id));
        var validated = await _h.PostAsync(s.Rig.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        Assert.False(validated.Json.GetProperty("passed").GetBoolean());
        Assert.Contains("exchange_rate_changed", await _h.ScalarAsync<string>("select array_to_string(validation_flags, ',') from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, abroad), StringComparison.Ordinal);
        Assert.DoesNotContain("exchange_rate_changed", await _h.ScalarAsync<string>("select array_to_string(validation_flags, ',') from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, home), StringComparison.Ordinal);
        await CalculateAsync(s, run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true });
        Assert.Equal(2_600m, await NetAsync(run, abroad));

        // Once a run of the period is locked, its rate is fixed: refused by the service and by the database for every login.
        var late = await AskAsync(s, 2.7m);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        var tooLate = await DecideAsync(s.Checker, late);
        Assert.NotEqual(HttpStatusCode.OK, tooLate.Status);
        Assert.Contains("errors.hrm.pay.fx.fixed", tooLate.Body, StringComparison.Ordinal);
        await RefusedAsync("ck_pay_period_rates_rules", "update hrm.pay_period_rates set superseded_at = now() where pay_period_id = $1 and superseded_at is null", s.Rig.Period.Id);
        await RefusedAsync("ck_pay_period_rates_rules", "update hrm.pay_period_rates set rate = 3 where pay_period_id = $1 and superseded_at is null", s.Rig.Period.Id);
        await RefusedAsync("ck_pay_period_rates_rules", "delete from hrm.pay_period_rates where pay_period_id = $1", s.Rig.Period.Id);
        Assert.True((await _h.GetAsync(s.Maker, Rates(s), Ct)).Json.GetProperty("fixed").GetBoolean());
    }

    [Fact]
    public async Task S175b_FR_HRM_PAY_37_R_2057_converted_pay_that_counts_for_tax_stays_incomplete_and_is_never_converted()
    {
        var s = await StageAsync();
        var (taxed, code) = await EmployeeAsync(s, 1_000m, flagged: true);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(s.Checker, await AskAsync(s, 2.5m))).Status);
        var run = await s.Rig.RunAsync();
        await CalculateAsync(s, run);
        var text = (await s.Rig.SummaryAsync(run)).GetRawText();
        Assert.Contains("errors.hrm.pay.calc.converted_statutory", text, StringComparison.Ordinal);
        Assert.Contains(code, text, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, taxed));
    }

    [Fact]
    public async Task S175b_FR_HRM_PAY_37_a_reference_rate_is_one_the_person_picks_and_a_wrong_rate_or_a_foreign_company_is_refused()
    {
        var s = await StageAsync();
        var type = Guid.CreateVersion7();
        var reference = Guid.CreateVersion7();
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.exchange_rate_types select (jsonb_populate_record(null::ref.exchange_rate_types,
                    jsonb_build_object('id', $1, 'code', $2, 'name_i18n', '{"en":"Test"}'::jsonb, 'is_active', true, 'is_deleted', false, 'is_default', false, 'created_at', now(), 'created_by', $1, 'updated_at', now(), 'updated_by', $1, 'row_version', 1))).*
                """, Ct, type, PayRunRig.Code("RT"));
            await AccessHarness.ExecAsync(owner, """
                insert into ref.exchange_rates (id, rate_type_id, from_currency, to_currency, rate_date, rate, source, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, $5, 2.75, 'manual', now(), $2, now(), $2, 1)
                """, Ct, reference, type, s.Foreign, s.Own, s.Rig.Period.End);
        }

        var listed = await _h.GetAsync(s.Maker, $"/api/hrm/pay-periods/{s.Rig.Period.Id}/reference-rates?currency={s.Foreign}", Ct);
        Assert.Contains(listed.Json.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == reference && i.GetProperty("rate").GetString() == "2.75");
        async Task<Answer> PostAsync(object body) => await _h.PostAsync(s.Maker, Rates(s), body, Ct);
        Assert.Contains("reference_or_manual", (await PostAsync(new { fromCurrency = s.Foreign, referenceRateId = reference, rate = 3m })).Body, StringComparison.Ordinal);
        Assert.Contains("reference_invalid", (await PostAsync(new { fromCurrency = s.Foreign, referenceRateId = type })).Body, StringComparison.Ordinal);
        Assert.Contains("currency_not_needed", (await PostAsync(new { fromCurrency = s.Own, rate = 3m, rateDate = PayRunRig.Iso(s.Rig.Period.End), source = "TEST" })).Body, StringComparison.Ordinal);
        Assert.Contains("rate_invalid", (await PostAsync(new { fromCurrency = s.Foreign, rate = -1m, rateDate = PayRunRig.Iso(s.Rig.Period.End), source = "TEST" })).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(new { fromCurrency = s.Foreign, rate = 3m })).Status); // its date and source are part of a typed rate
        var asked = await PostAsync(new { fromCurrency = s.Foreign, referenceRateId = reference });
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(s.Checker, asked.Json.GetProperty("requestId").GetGuid())).Status);
        Assert.Equal(reference, await _h.ScalarAsync<Guid>("select reference_rate_id from hrm.pay_period_rates where pay_period_id = $1 and rate = 2.75", Ct, s.Rig.Period.Id));

        // Someone whose roles cover another company sees nothing of this period; without the permission it is refused.
        var other = await PayRunRig.CreateAsync(_h, fx);
        var outsider = await _h.UserAsync(Ct);
        await _h.AssignAsync(outsider, await _h.RoleAsync(Ct, ["hrm.pay_period_rates.read", "hrm.pay_period_rates.manage"], [("*", "all")]), other.Company, s.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(outsider, Rates(s), Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(outsider, Rates(s), new { fromCurrency = s.Foreign, rate = 1m, rateDate = PayRunRig.Iso(s.Rig.Period.End), source = "TEST" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct), Rates(s), Ct)).Status);
    }

    [Fact]
    public async Task S175b_FR_HRM_PAY_37_FR_XM_27_GHR_06_one_screen_shows_every_company_in_scope_each_with_its_own_run_and_currency_and_nothing_of_another()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 7_000m, own: true);
        await EmployeeAsync(s, 1_000m); // agreed in another currency: the period still needs a rate
        var run = await s.Rig.RunAsync();
        await CalculateAsync(s, run);
        var other = await PayRunRig.CreateAsync(_h, fx);
        var day = PayRunRig.Iso(s.Rig.Period.Start.AddDays(3));

        // The two companies by name, never every company: the screen lists at most 200 pay groups and the shared test customer may hold more.
        async Task<Guid> ReaderAsync(bool amounts, params Guid[] companies)
        {
            var user = await _h.UserAsync(Ct);
            var role = await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")], amounts ? [("*", "class:salary", "read_only")] : [("*", "class:salary", "hidden")]);
            foreach (var company in companies)
            {
                await _h.AssignAsync(user, role, company, s.Rig.Today.AddDays(-1), null, Ct);
            }

            return user;
        }

        async Task<List<JsonElement>> RowsAsync(Guid user)
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/pay/companies?day={day}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return [.. answer.Json.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("companyId").GetGuid() == s.Rig.Company || i.GetProperty("companyId").GetGuid() == other.Company).Select(i => i.Clone())];
        }

        var both = await RowsAsync(await ReaderAsync(true, s.Rig.Company, other.Company));
        Assert.Equal(new[] { s.Rig.Company, other.Company }.Order(), both.Select(i => i.GetProperty("companyId").GetGuid()).Order());
        var mine = both.Single(i => i.GetProperty("companyId").GetGuid() == s.Rig.Company);
        Assert.Equal(s.Rig.Period.Id, mine.GetProperty("period").GetProperty("id").GetGuid());
        Assert.Equal([s.Foreign], mine.GetProperty("missingRates").EnumerateArray().Select(c => c.GetString()));
        var shown = Assert.Single(mine.GetProperty("runs").EnumerateArray());
        Assert.Equal((run, s.Own, 1), (shown.GetProperty("id").GetGuid(), shown.GetProperty("currencyCode").GetString(), shown.GetProperty("incomplete").GetInt32()));
        Assert.Equal(JsonValueKind.Null, shown.GetProperty("payments").ValueKind); // payments and journals need their own permission
        Assert.Empty(both.Single(i => i.GetProperty("companyId").GetGuid() == other.Company).GetProperty("runs").EnumerateArray());

        // With the rate approved and the run calculated again nothing is missing, and the total is the run's own: 7,000 + 1,000 x 2.5.
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(s.Checker, await AskAsync(s, 2.5m))).Status);
        await CalculateAsync(s, run, "recalculate", new { acceptOpenItems = true, freshSnapshot = true });
        mine = (await RowsAsync(await ReaderAsync(true, s.Rig.Company, other.Company))).Single(i => i.GetProperty("companyId").GetGuid() == s.Rig.Company);
        Assert.Empty(mine.GetProperty("missingRates").EnumerateArray());
        Assert.Equal((0, 9_500m), (mine.GetProperty("runs")[0].GetProperty("incomplete").GetInt32(), mine.GetProperty("runs")[0].GetProperty("totals").GetProperty("net").GetDecimal()));

        // The salary class hidden: the same rows without an amount. One company's reader: only that company, also in the count.
        Assert.Equal(JsonValueKind.Null, (await RowsAsync(await ReaderAsync(false, s.Rig.Company, other.Company))).Single(i => i.GetProperty("companyId").GetGuid() == s.Rig.Company).GetProperty("runs")[0].GetProperty("totals").ValueKind);
        var narrow = await _h.GetAsync(await ReaderAsync(true, other.Company), $"/api/hrm/pay/companies?day={day}", Ct);
        Assert.Equal(1, narrow.Json.GetProperty("companies").GetInt32());
        Assert.DoesNotContain(s.Rig.Company.ToString(), narrow.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(run.ToString(), narrow.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct), "/api/hrm/pay/companies", Ct)).Status);
    }

    [Fact]
    public async Task S175b_review_M1_L1_L2_GHR_06_payments_and_journal_of_a_company_need_the_right_in_that_company_and_ones_own_payslip_never_opens_the_totals()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 7_000m, own: true);
        var run = await s.Rig.RunAsync();
        await CalculateAsync(s, run);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        var other = await PayRunRig.CreateAsync(_h, fx);
        var day = PayRunRig.Iso(s.Rig.Period.Start.AddDays(3));

        async Task<JsonElement> RunOfAsync(Guid user)
        {
            var answer = await _h.GetAsync(user, $"/api/hrm/pay/companies?day={day}", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("companyId").GetGuid() == s.Rig.Company).GetProperty("runs")[0].Clone();
        }

        // The runs in both companies; payments and journals in one only.
        async Task<Guid> ReaderAsync(Guid rightsIn)
        {
            var user = await _h.UserAsync(Ct);
            var runs = await _h.RoleAsync(Ct, ["hrm.pay_runs.read"], [("*", "all")]);
            await _h.AssignAsync(user, runs, s.Rig.Company, s.Rig.Today.AddDays(-1), null, Ct);
            await _h.AssignAsync(user, runs, other.Company, s.Rig.Today.AddDays(-1), null, Ct);
            await _h.AssignAsync(user, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.pay.journal.read"], [("*", "all")]), rightsIn, s.Rig.Today.AddDays(-1), null, Ct);
            return user;
        }

        var elsewhere = await RunOfAsync(await ReaderAsync(other.Company));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (elsewhere.GetProperty("payments").ValueKind, elsewhere.GetProperty("journal").ValueKind));
        var here = await RunOfAsync(await ReaderAsync(s.Rig.Company));
        Assert.Equal((0, 0), (here.GetProperty("payments").GetProperty("batches").GetInt32(), here.GetProperty("journal").GetProperty("waiting").GetInt32()));

        // A payroll reader whose role hides the salary class and who is an employee too: the right to their own payslip is no right to the company's totals.
        var reader = await _h.UserAsync(Ct, null, "employee");
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "hidden")]), s.Rig.Company, s.Rig.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay_results.read"], [("*", "own")], [("*", "class:salary", "read_only")]), null, s.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(JsonValueKind.Null, (await RunOfAsync(reader)).GetProperty("totals").ValueKind);
        Task<long> LoggedAsync(Guid user) => _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_runs' and 'total_net' = any(fields)", Ct, user);
        Assert.Equal(0L, await LoggedAsync(reader));

        // Who does see the totals is in the access log.
        var payroll = await _h.UserAsync(Ct);
        await _h.AssignAsync(payroll, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay_results.read"], [("*", "all")], [("*", "class:salary", "read_only")]), s.Rig.Company, s.Rig.Today.AddDays(-1), null, Ct);
        Assert.Equal(7_000m, (await RunOfAsync(payroll)).GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Equal(1L, await LoggedAsync(payroll));
    }

    [Fact]
    public async Task S175b_review_M5_FR_XM_32_FR_HRM_PAY_37_nobody_approves_the_rate_their_own_salary_is_paid_at_but_may_ask_for_it()
    {
        var s = await StageAsync();
        var (abroad, _) = await EmployeeAsync(s, 1_000m);
        var (home, _) = await EmployeeAsync(s, 7_000m, own: true);
        var request = await AskAsync(s, 2.5m);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, abroad, s.Checker);
        var own = await DecideAsync(s.Checker, request);
        Assert.NotEqual(HttpStatusCode.OK, own.Status);
        Assert.Contains("errors.hrm.pay.fx.own_pay", own.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_period_rates where pay_period_id = $1", Ct, s.Rig.Period.Id));

        // The one who is paid at it may ask; a colleague of the same pay group paid in the company's currency may approve.
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, abroad);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, abroad, s.Maker);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, home, s.Checker);
        var approved = await DecideAsync(s.Checker, request);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    [Fact]
    public async Task S175b_review_M3_L4_FR_HRM_PAY_16_37_a_paid_month_moved_to_another_currency_is_settled_at_its_approved_rate_and_its_arrears_stay_out_of_a_tax_base()
    {
        var s = await StageAsync();
        var from = s.Rig.Period.Start.AddDays(-90);
        var component = await s.Rig.ComponentAsync("earning", 1, new { validFrom = PayRunRig.Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new Dictionary<string, bool>() });
        async Task<Guid> StructureAsync(string currency)
        {
            var created = await _h.PostAsync(s.Rig.Manager, "/api/hrm/salary-structures", new { companyId = s.Rig.Company, code = PayRunRig.Code("S"), nameI18n = new { en = "Pay", ur = "تنخواہ" } }, Ct);
            var id = created.Json.GetProperty("id").GetGuid();
            var set = await _h.PutAsync(s.Rig.Manager, $"/api/hrm/salary-structures/{id}", new
            {
                rowVersion = created.Json.GetProperty("rowVersion").GetInt64(),
                components = new { validFrom = PayRunRig.Iso(from), items = new[] { new { componentId = component.Id, evaluationOrder = 1, isMandatory = false, currencyCode = currency } } },
            }, Ct);
            Assert.True(set.Status == HttpStatusCode.OK, set.Body);
            return id;
        }

        var (ownPay, foreignPay) = (await StructureAsync(s.Own), await StructureAsync(s.Foreign));
        var employment = await s.Rig.HireAsync(from);
        await s.Rig.PayAsync(employment, ownPay, from, (component.Id, 2_000m));
        var run = await s.Rig.RunAsync();
        await CalculateAsync(s, run);
        Assert.Equal(2_000m, await NetAsync(run, employment));
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1", Ct, run);

        // The month is moved to 1,000 of the other currency afterwards; from the next month the company's currency again.
        async Task ReviseAsync(Guid structure, DateOnly day, decimal amount)
        {
            var done = await _h.PostAsync(s.Rig.Manager, $"/api/hrm/employments/{employment}/compensation", new { structureId = structure, validFrom = PayRunRig.Iso(day), reasonCode = "increment", lines = new[] { new { componentId = component.Id, amount } } }, Ct);
            Assert.True(done.Status == HttpStatusCode.Created, done.Body);
        }

        await ReviseAsync(foreignPay, s.Rig.Period.Start, 1_000m);
        await ReviseAsync(ownPay, s.Rig.Period.End.AddDays(1), 2_000m);
        var body = new { employmentId = employment };
        var lacking = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay/retro/preview", body, Ct);
        Assert.Contains("errors.hrm.pay.calc.currency_rate_missing", lacking.Body, StringComparison.Ordinal);

        // The step the message points to helps: the first rate of the paid month is approved, and the difference is 1,000 x 2.5 less 2,000.
        var approved = await DecideAsync(s.Checker, await AskAsync(s, 2.5m));
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var settled = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay/retro/preview", body, Ct);
        var difference = Assert.Single(Assert.Single(settled.Json.GetProperty("periods").EnumerateArray()).GetProperty("differences").EnumerateArray());
        Assert.Equal((2_000m, 2_500m, 500m), (difference.GetProperty("paid").GetDecimal(), difference.GetProperty("shouldBe").GetDecimal(), difference.GetProperty("difference").GetDecimal()));

        // The component counts for tax from the next month: the arrears hold converted money, so they never enter that base (R-2066) although the salary is in the company's currency again.
        await _h.ExecAsync("""
            insert into hrm.retro_adjustments select (jsonb_populate_record(null::hrm.retro_adjustments, jsonb_build_object('id', gen_random_uuid(), 'company_id', $1::uuid, 'employment_id', $2::uuid, 'original_run_id', $3::uuid,
                'original_pay_period_id', $4::uuid, 'cause_type', 'compensation', 'component_id', $5::uuid, 'amount', 500, 'currency_code', $6::text, 'status', 'pending', 'created_at', now(), 'created_by', $1::uuid, 'updated_at', now(), 'updated_by', $1::uuid, 'row_version', 1))).*
            """, Ct, s.Rig.Company, employment, run, s.Rig.Period.Id, component.Id, s.Own);
        await _h.ExecAsync("update hrm.pay_component_versions set statutory_flags = '{\"taxable\": true}' where component_id = $1", Ct, component.Id);
        var next = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, s.Rig.Group, s.Rig.Period.End.AddDays(1));
        if (s.Rig.Today <= s.Rig.Period.End.AddDays(1))
        {
            _h.Clock.Advance(TimeSpan.FromDays(1)); // on the first day of a month no cut-off date of that month has passed yet (R-3220)
        }

        await _h.ExecAsync("update hrm.pay_periods set cut_off_date = $1 where id = $2", Ct, s.Rig.Today.AddDays(-1), next);
        var later = await s.Rig.RunAsync(next);
        await s.Rig.AskAsync(later);
        await s.Rig.RunJobsAsync();
        Assert.Contains("errors.hrm.pay.calc.converted_statutory", (await s.Rig.SummaryAsync(later)).GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, later));
    }

    private async Task RefusedAsync(string constraint, string sql, params object?[] values)
    {
        var refused = await Assert.ThrowsAsync<PostgresException>(() => _h.ExecAsync(sql, Ct, values));
        Assert.Equal(constraint, refused.ConstraintName);
    }
}
