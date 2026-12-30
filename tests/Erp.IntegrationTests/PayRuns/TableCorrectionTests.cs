using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// The newest version of a tax or rate table corrected from its first day, or taken away, while no calculated run reaches it (G7, B39, R-3764; FR-HRM-PAY-17, FR-XM-05, FR-XM-32). TEST ONLY tables and
/// figures; no statutory value.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class TableCorrectionTests(TenancyFixture fx) : IAsyncLifetime
{
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object[] Slabs(decimal second) => new object[]
    {
        new { seq = 1, lowerBound = 0m, upperBound = 600_000m, fixedAmount = 0m, rate = 0m }, new { seq = 2, lowerBound = 600_000m, upperBound = (decimal?)null, fixedAmount = 0m, rate = second },
    };

    private Task<string> RatesAsync(Guid table) => _h.ScalarAsync<string>("select string_agg(trim_scale(rate)::text, ',' order by seq) from hrm.statutory_table_rows where table_id = $1", Ct, table);

    private Task<string> VersionsAsync(string code) =>
        _h.ScalarAsync<string>("select string_agg(valid_from || '>' || coalesce(valid_to::text, ''), '|' order by valid_from) from hrm.statutory_tables where code = $1", Ct, code);

    private async Task<Answer> CorrectAsync(Guid user, Guid table, object? rows, bool? takeAway = null, string? reason = "Typed wrong") => await _h.PostAsync(user, $"/api/hrm/pay/tax/tables/{table}/correct", new
    {
        reason, takeAway, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.statutory_tables where id = $1", Ct, table), description = takeAway == true ? null : new { en = "TEST corrected" }, rows,
    }, Ct);

    private async Task DecideAsync(Guid user, Answer held, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var decided = await _h.PostAsync(user, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        Assert.True(decided.Status == expected, decided.Body);
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_17_FR_XM_32_a_table_in_force_that_no_run_used_is_corrected_from_its_first_day_by_two_people_and_is_on_the_exception_report()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (first, code) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var employment = await t.Rig.HireAsync(t.Periods[0].Start.AddDays(-100));
        await t.Rig.PayAsync(employment, t.Structure, t.Periods[0].Start, (t.Basic, 100_000m));
        await TaxTestSupport.RuleAsync(_h, t.Rig, code, "period_end");
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");

        // In force since the start of the tax year, a rate typed wrong; no run was calculated yet.
        var listed = await _h.GetAsync(maker, $"/api/hrm/pay/tax/tables?code={code}&companyId={t.Rig.Company}", Ct);
        Assert.True(listed.Status == HttpStatusCode.OK, listed.Body);
        Assert.True(listed.Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == first).GetProperty("correctable").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await CorrectAsync(maker, first, Slabs(0.10m), reason: " ")).Status);
        var held = await CorrectAsync(maker, first, Slabs(0.10m));
        Assert.Equal("errors.hrm.tax.table_correct_waiting", (await CorrectAsync(maker, first, Slabs(0.12m))).Text("title"));
        await DecideAsync(maker, held, HttpStatusCode.Forbidden); // never one's own
        Assert.Equal("0,0.05,0.15", await RatesAsync(first));
        await DecideAsync(checker, held);
        Assert.Equal("0,0.1", await RatesAsync(first)); // the same version, from the same day, with the right rates
        Assert.Equal($"{PayRunRig.Iso(t.Periods[0].Start)}>", await VersionsAsync(code));
        Assert.Equal($"{maker}|{checker}|Typed wrong", await _h.ScalarAsync<string>("""
            select e.payload->>'requested_by' || '|' || (e.payload->>'approved_by') || '|' || (e.payload->>'reason') from (select event_type, details->'payload' as payload from aud.security_events) e
            where e.event_type = 'hrm.statutory_table.corrected' and e.payload->>'kind' = 'override' and e.payload->>'table' = $1
            """, Ct, code));

        // The next run uses it: 100,000 a month is 1,200,000 a year, 10% of the 600,000 above the first band: 60,000, 5,000 a month.
        var run = await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        Assert.Equal(5_000m, await TaxTestSupport.TaxOfAsync(_h, t, run, employment));

        // Now a run rests on it: not final, so it is cancelled first; final, so it is never corrected (FR-XM-05). The database says the same to every login.
        Assert.Equal("errors.hrm.tax.table_correct_open_run", (await CorrectAsync(maker, first, Slabs(0.20m))).Text("title"));
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        Assert.Equal("errors.hrm.tax.table_correct_final_run", (await CorrectAsync(maker, first, Slabs(0.20m))).Text("title"));

        // Opened again it is still a payroll somebody was paid from (R-3822): not "cancel that run first".
        await _h.ExecAsync("""
            update hrm.pay_runs set status = 'calculated', reopened_reason = 'TEST by hand', workflow_instance_id = null,
                   stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'reopened', 'at', now(), 'by', created_by, 'reason', 'TEST by hand')) where id = $1
            """, Ct, run);
        Assert.Equal("errors.hrm.tax.table_correct_final_run", (await CorrectAsync(maker, first, Slabs(0.20m))).Text("title"));
        listed = await _h.GetAsync(maker, $"/api/hrm/pay/tax/tables?code={code}&companyId={t.Rig.Company}", Ct);
        Assert.False(listed.Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == first).GetProperty("correctable").GetBoolean());
        foreach (var login in new[] { TenantLogins.Owner, TenantLogins.ReadWrite })
        {
            await using var c = await fx.OpenTenantAsync(_h.Code, login, Ct);
            await using var tx = await c.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(c, "select set_config('erp.statutory_correction', $1, true)", Ct, first.ToString()); // naming the version is not enough
            var refused = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.statutory_table_rows set rate = 0.5 where table_id = $1 and seq = 2", Ct, first));
            Assert.Equal("ck_statutory_table_fixed", refused.ConstraintName);
        }

        Assert.Equal("0,0.1", await RatesAsync(first));
    }

    [Fact]
    public async Task G7_FR_HRM_PAY_17_a_version_that_should_not_exist_is_taken_away_and_the_one_before_goes_on_and_only_the_newest_is_ever_touched()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (first, code) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var ahead = t.Rig.Today.AddDays(40);
        var added = await _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code, kind = "slab", companyId = t.Rig.Company, validFrom = PayRunRig.Iso(ahead), description = new { en = "TEST second" }, rows = Slabs(0.30m),
        }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        var second = await _h.ScalarAsync<Guid>("select id from hrm.statutory_tables where code = $1 and valid_to is null", Ct, code);
        var before = await VersionsAsync(code);
        Assert.Contains("|", before, StringComparison.Ordinal);

        var page = await _h.GetAsync(maker, $"/api/hrm/pay/tax/tables?code={code}&companyId={t.Rig.Company}", Ct);
        Web.WebAnswers.Same("tax-tables", page.Json, "kind", "source", "correctable", "fixedReason");
        Assert.Equal("errors.hrm.tax.table_correct_newer_version", (await CorrectAsync(maker, first, Slabs(0.10m))).Text("title"));
        var held = await CorrectAsync(maker, second, null, takeAway: true);
        Assert.Equal(before, await VersionsAsync(code));
        await DecideAsync(checker, held);
        Assert.Equal($"{PayRunRig.Iso(t.Periods[0].Start)}>", await VersionsAsync(code)); // the first goes on without a gap
        Assert.Equal("0,0.05,0.15", await RatesAsync(first));

        // Somebody changed the version after the page was read: said so, nothing overwritten.
        var stale = await _h.PostAsync(maker, $"/api/hrm/pay/tax/tables/{first}/correct", new { reason = "x", rowVersion = 999, description = new { en = "x" }, rows = Slabs(0.10m) }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.tax.table_correct_changed"), (stale.Status, stale.Text("title")));
        var officer = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await CorrectAsync(officer, first, Slabs(0.10m))).Status);
    }

    private static object Row(int seq, decimal? lower, decimal? upper, decimal rate) => new { seq, lowerBound = lower, upperBound = upper, fixedAmount = 0m, rate };

    [Fact]
    public async Task G24_FR_HRM_PAY_17_FR_XM_32_an_overlap_is_refused_a_gap_and_a_rate_of_500_percent_are_saved_only_when_accepted_and_the_second_person_reads_them_with_every_line()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        await t.Rig.SettingAsync("hrm.pay.change_approval", true);
        var code = "test.look_" + Guid.NewGuid().ToString("N")[..8];
        Task<Answer> Add(object[] rows, bool? acceptWarnings = null) => _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code, kind = "slab", companyId = t.Rig.Company, validFrom = PayRunRig.Iso(t.Rig.Today.AddYears(4)), description = new { en = "TEST ONLY look" }, rows, acceptWarnings,
        }, Ct);

        // Two lines for one amount: never, accepted or not, and the line is named.
        var twice = await Add([Row(1, 0m, 600_000m, 0m), Row(2, 500_000m, null, 0.05m)], true);
        Assert.Equal(HttpStatusCode.BadRequest, twice.Status);
        Assert.Contains("rows[1].lowerBound", twice.Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.tax.table_rows_overlap", twice.Body, StringComparison.Ordinal);

        // A line without a currency is a line of the same table (R-3913): the same refusal; a second currency is refused with its line; a right table is not warned about.
        static object Money(int seq, decimal? lower, decimal? upper, string? currency) => new { seq, lowerBound = lower, upperBound = upper, fixedAmount = 0m, rate = 0m, currencyCode = currency };
        var mixed = await Add([Money(1, 0m, 600_000m, null), Money(2, 500_000m, null, "PKR")], true);
        Assert.Contains("errors.hrm.tax.table_rows_overlap", mixed.Body, StringComparison.Ordinal);
        var two = await Add([Money(1, 0m, 600_000m, "PKR"), Money(2, 600_000m, null, "USD")], true);
        Assert.Equal(HttpStatusCode.BadRequest, two.Status);
        Assert.Contains("rows[1].currencyCode", two.Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.tax.table_currencies", two.Body, StringComparison.Ordinal);

        // A gap and 500%: said first, nothing asked for yet.
        object[] odd = [Row(1, 0m, 600_000m, 0m), Row(2, 700_000m, null, 5m)];
        var warned = await Add(odd);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.tax.table_warnings"), (warned.Status, warned.Text("title")));
        Web.WebAnswers.Same("tax-table-warnings", warned.Json, "title", "code", "textKey", "value", "seq");
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where requested_by = $1", Ct, maker));

        var held = await Add(odd, true);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var pending = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        var change = pending.Json.GetProperty("toDecide").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == held.Json.GetProperty("requestId").GetGuid());
        var details = change.GetProperty("details").EnumerateArray().Select(d => (d.GetProperty("label").GetString(), d.GetProperty("type").GetString(), d.GetProperty("text").GetString())).ToList();
        Assert.Contains(("hrm.tax.table_warning.gap", "text", "600000 – 700000"), details);
        Assert.Contains(("hrm.tax.table_warning.rate_above_one", "text", "2: 500%"), details);
        Assert.Equal(["1. 0 – 600000: 0 + 0%", "2. 700000 +: 0 + 500%"],
            change.GetProperty("details").EnumerateArray().Single(d => d.GetProperty("label").GetString() == "hrm.tax.change.detail.rows").GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        Web.WebAnswers.Same("tax-table-approval", change.GetProperty("details"), "label", "type", "items");
        await DecideAsync(checker, held);
        Assert.Equal("0,5", await _h.ScalarAsync<string>("select string_agg(trim_scale(r.rate)::text, ',' order by r.seq) from hrm.statutory_table_rows r join hrm.statutory_tables h on h.id = r.table_id where h.code = $1", Ct, code));

        // A right table whose first band has no currency: no warning, asked for at once.
        var right = await _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code = code + "r", kind = "slab", companyId = t.Rig.Company, validFrom = PayRunRig.Iso(t.Rig.Today.AddYears(4)), description = new { en = "TEST ONLY look" }, rows = new[] { Money(1, 0m, 600_000m, null), Money(2, 600_000m, null, "PKR") },
        }, Ct);
        Assert.True(right.Status == HttpStatusCode.Accepted, right.Body);

        // The correction of a version asks the same.
        var table = await _h.ScalarAsync<Guid>("select id from hrm.statutory_tables where code = $1", Ct, code);
        Assert.Equal("errors.hrm.tax.table_warnings", (await CorrectAsync(maker, table, odd)).Text("title"));
        Assert.Contains("errors.hrm.tax.table_rows_overlap", (await CorrectAsync(maker, table, new[] { Row(1, 0m, null, 0m), Row(2, 5m, null, 0m) })).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Accepted, (await CorrectAsync(maker, table, Slabs(0.10m))).Status);
    }

    [Fact]
    public async Task G24_FR_HRM_PAY_21_FR_XM_05_a_version_that_reaches_a_calculated_month_is_refused_when_it_is_entered_and_the_second_person_reads_why()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (_, code) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var employment = await t.Rig.HireAsync(t.Periods[0].Start.AddDays(-100));
        await t.Rig.PayAsync(employment, t.Structure, t.Periods[0].Start, (t.Basic, 100_000m));
        await TaxTestSupport.RuleAsync(_h, t.Rig, code, "period_end");
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        await t.Rig.SettingAsync("hrm.pay.change_approval", true);
        Task<Answer> Add(DateOnly from) => _h.PostAsync(maker, "/api/hrm/pay/tax/tables", new
        {
            code, kind = "slab", companyId = t.Rig.Company, validFrom = PayRunRig.Iso(from), description = new { en = "TEST second" }, rows = Slabs(0.30m),
        }, Ct);

        // Asked for while the second month was still open; then that month is calculated.
        var waiting = await Add(t.Periods[1].Start);
        Assert.True(waiting.Status == HttpStatusCode.Accepted, waiting.Body);
        await TaxTestSupport.CalculateAsync(t, t.Periods[0]);
        await TaxTestSupport.CalculateAsync(t, t.Periods[1]);

        var pending = await _h.GetAsync(checker, "/api/iam/maker-checker-requests/pending", Ct);
        var change = pending.Json.GetProperty("toDecide").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == waiting.Json.GetProperty("requestId").GetGuid());
        Assert.False(change.GetProperty("canApprove").GetBoolean());
        Assert.Equal("errors.hrm.tax.table_month_calculated", change.GetProperty("approveProblem").GetString());
        var tried = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{waiting.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.hrm.tax.table_month_calculated"), (tried.Status, tried.Text("title")));

        // Entered now, it is refused at once, with the first day that is possible; that day is taken.
        var refused = await Add(t.Periods[0].Start.AddDays(20));
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.tax.table_month_calculated"), (refused.Status, refused.Text("title")));
        Web.WebAnswers.Same("tax-table-calculated", refused.Json, "title");
        Assert.Equal(PayRunRig.Iso(t.Periods[1].End.AddDays(1)), refused.Text("firstPossible"));
        Assert.Equal(HttpStatusCode.Accepted, (await Add(t.Periods[1].End.AddDays(1))).Status);

        // The words are those of the database's own refusal (nobody passes it by another way).
        await using var c = await fx.OpenTenantAsync(_h.Code, TenantLogins.ReadWrite, Ct);
        var database = await Assert.ThrowsAsync<PostgresException>(() => AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), $1, $2, 'tenant', 'slab', '{"en": "TEST"}'::jsonb, $3, now(), gen_random_uuid(), now(), gen_random_uuid())
            """, Ct, code + "x", t.Rig.Company, t.Periods[1].End));
        Assert.Equal("ck_statutory_table_fixed", database.ConstraintName);
    }

    /// <summary>
    /// A payroll run of the months the table reaches, and the decision about the table, at the same moment (R-3821, R-3822): what a run writes about itself never blocks the decision (it did, and the two could
    /// wait for each other); a run that is being calculated is waited for, and then the correction is refused.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task G7_R_3821_R_3822_FR_HRM_PAY_17_a_correction_waits_for_a_run_that_is_being_calculated_and_for_nothing_else(bool calculated)
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var (table, _) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var held = await CorrectAsync(maker, table, Slabs(0.10m));
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var run = await t.Rig.RunAsync(t.Periods[0].Id);

        await using var c = await _h.OwnerAsync(null, Ct);
        var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, calculated ? "update hrm.pay_runs set status = 'calculated' where id = $1" : "select 1 from hrm.pay_runs where id = $1 for key share", Ct, run); // the second: what a row naming the run takes
        var deciding = _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Checked" }, Ct);
        if (!calculated)
        {
            var decided = await deciding.WaitAsync(TimeSpan.FromMinutes(2), Ct); // only so that a wait for ever ends the test
            Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
            Assert.Equal("0,0.1", await RatesAsync(table));
            await tx.DisposeAsync();
            return;
        }

        await _h.UntilBlockedByAsync(c, deciding, Ct);
        await tx.CommitAsync(Ct);
        var refused = await deciding;
        Assert.Contains("errors.hrm.tax.table_correct_open_run", refused.Body, StringComparison.Ordinal);
        Assert.Equal("0,0.05,0.15", await RatesAsync(table));
    }

    /// <summary>R-3825: a company fund year that was approved or locked was worked out with the table of its day, so the version it read stays; one that only waits for a decision, or that used another table, holds nothing.</summary>
    [Fact]
    public async Task G7_R_3825_FR_HRM_PAY_17_FR_HRM_PAY_20_a_table_an_approved_company_fund_was_worked_out_with_is_not_corrected()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var start = new DateOnly(rig.Today.Year - 2, 7, 1);
        var end = start.AddYears(1).AddDays(-1);
        var (rate, rateCode) = await TaxTestSupport.SingleAsync(_h, rig.Company, end.AddDays(-10), "rate", 0.05m);
        var (other, _) = await TaxTestSupport.SingleAsync(_h, rig.Company, end.AddDays(-10), "rate", 0.05m);
        var fund = "test_fund_" + Guid.NewGuid().ToString("N")[..6];
        var (_, version) = await _h.ActivePolicyAsync(rig.Hr, rig.Company, "company_fund", new
        {
            baseKinds = Kinds, tableDate = "period_end", rateTable = rateCode, rounding = new { unit = 1, mode = "half_up" },
        }, start.AddYears(-1), Ct, fund);
        var year = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.company_contributions (id, company_id, fund_code, period_start, period_end, base_kind, base_amount, currency_code, base_source, file_ids, entered_by, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'test_profit', 1000, 'PKR', 'TEST', array[$1]::uuid[], $1, 'draft', now(), $1, now(), $1, 1)
            """, Ct, year, rig.Company, fund, start, end);
        Assert.Equal("", await WordAsync(rate));
        await _h.ExecAsync("update hrm.company_contributions set status = 'approved', policy_version_id = $2, approved_by = $2, approved_at = now(), rate = 0.05, liability = 50, distributed = 0, undistributed = 50, eligible_workers = 0, calculation = '[]' where id = $1", Ct, year, version);
        Assert.Equal(("company_fund", ""), (await WordAsync(rate), await WordAsync(other)));
        var refused = await CorrectAsync(maker, rate, new object[] { new { seq = 1, rate = 0.04m } });
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.tax.table_correct_company_fund"), (refused.Status, refused.Text("title")));
    }

    private static readonly string[] Kinds = ["test_profit"];

    private Task<string> WordAsync(Guid table) => _h.ScalarAsync<string>("select coalesce(hrm.statutory_table_correction_refusal($1), '')", Ct, table);

    /// <summary>R-3822: payroll of one company sees on its report the corrected tables of its own companies, never another company's.</summary>
    [Fact]
    public async Task G7_R_3822_FR_XM_32_payroll_sees_the_corrected_tables_of_its_own_companies_only()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        var since = _h.Clock.UtcNow;
        var (own, ownCode) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, t.Periods[0].Start);
        var (shared, sharedCode) = await TaxTestSupport.SlabAsync(_h, null, t.Rig.Today.AddDays(400));
        var maker = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        await DecideAsync(checker, await CorrectAsync(maker, own, Slabs(0.10m)));
        await DecideAsync(checker, await CorrectAsync(maker, shared, Slabs(0.10m)));

        string[] rights = ["hrm.pay_reports.read", "hrm.pay_runs.read"];
        async Task<string> SeenAsync(Guid? company)
        {
            var reader = await _h.UserAsync(Ct);
            await _h.AssignAsync(reader, await _h.RoleAsync(Ct, rights, [("*", "all")], []), company, t.Rig.Today.AddDays(-1), null, Ct);
            var page = await _h.GetAsync(reader, "/api/hrm/pay/exceptions?limit=200&from=" + Uri.EscapeDataString(since.ToString("O")), Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            return (page.Body.Contains(ownCode, StringComparison.Ordinal) ? "own" : "-") + "," + (page.Body.Contains(sharedCode, StringComparison.Ordinal) ? "shared" : "-");
        }

        Assert.Equal("own,-", await SeenAsync(t.Rig.Company));
        Assert.Equal("-,-", await SeenAsync(await _h.CompanyAsync(Ct)));
        Assert.Equal("own,shared", await SeenAsync(null)); // a table of the whole customer is for who reads the reports of all companies
    }
}
