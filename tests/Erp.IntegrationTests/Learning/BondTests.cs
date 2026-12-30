using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Learning;

/// <summary>
/// Training bonds of slice S1.50b item 7 through the real API, the real final settlement (S1.43) and a real PostgreSQL: FR-HRM-LND-06 (an active bond is recovered in the
/// settlement by its rule, pro rata by whole months not served or in full, a waived bond recovers nothing, the lock closes the bond), FR-XM-29 (a settlement cannot be sent with
/// an active bond and no bond line), FR-XM-32 (a waiver is decided by somebody else), GHR-06 (amounts need the salary class), the daily job (an ended obligation is fulfilled).
/// <para><b>Every amount, month count and rule here is FICTIONAL and for tests only</b>; none stands for any contract or law (AS-4). Dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BondTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Bonds = "/api/hrm/learning/bonds";
    private const string S = SettlementRig.Settlements;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => SettlementRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A rig with a leaver who retired on the 20th of last month (nothing else to settle), and the first day of the 12-month bond that has 4 whole months served on that day.</summary>
    private async Task<(SettlementRig Rig, Guid Employment, Guid Separation, DateOnly LastDay, DateOnly From, DateOnly Until)> LeaverAsync()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync(grantsNone: true);
        var lastDay = r.LastMonth.AddDays(19);
        var (e, _) = await r.HireAsync(r.LastMonth.AddYears(-2), 60_000m);
        var separation = await r.SeparationAsync(e, "retirement", r.LastMonth, 0, lastDay, completed: true);
        var from = lastDay.AddDays(1).AddMonths(-4);
        return (r, e, separation, lastDay, from, from.AddMonths(12).AddDays(-1));
    }

    private async Task<Guid> BondAsync(SettlementRig r, Guid employment, decimal amount, DateOnly from, DateOnly until, string rule, Guid? by = null)
    {
        var currency = await _h.ScalarAsync<string>("select currency_code from hrm.compensation_assignments where employment_id = $1 order by valid_from desc limit 1", Ct, employment);
        var made = await _h.PostAsync(by ?? r.Hr, Bonds, new { employmentId = employment, amount, currencyCode = currency, obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = rule, note = "TEST bond" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private Task<string> StatusOfAsync(Guid bond) => _h.ScalarAsync<string>("select status from hrm.training_bonds where id = $1", Ct, bond);

    private static JsonElement? LineOf(JsonElement detail, string kind) =>
        detail.GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("kind").GetString() == kind).Select(l => (JsonElement?)l).SingleOrDefault();

    [Fact]
    public async Task FR_HRM_LND_06_FR_XM_29_an_active_pro_rata_bond_shows_in_the_settlement_by_months_not_served_and_the_lock_closes_it_as_recovered()
    {
        var (r, e, separation, lastDay, from, until) = await LeaverAsync();
        var bond = await BondAsync(r, e, 12_000m, from, until, "pro_rata");

        // The preview on the last day: 12 whole months, 4 served, 8 not served = 8,000 (TEST ONLY); the same on another day and in full on the day before the obligation ended.
        var preview = await _h.GetAsync(r.Hr, $"{Bonds}/{bond}/recovery?lastWorkingDay={Iso(lastDay)}", Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal((12, 4, 8_000m), (preview.Json.GetProperty("totalMonths").GetInt32(), preview.Json.GetProperty("servedMonths").GetInt32(), preview.Json.GetProperty("amount").GetDecimal()));
        Assert.Equal(0m, (await _h.GetAsync(r.Hr, $"{Bonds}/{bond}/recovery?lastWorkingDay={Iso(until)}", Ct)).Json.GetProperty("amount").GetDecimal());

        var id = await r.OpenAsync(separation);
        var run = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        var calculated = await r.CalculateAsync(id);
        var line = LineOf(calculated, "bond_recovery")!.Value;
        Assert.Equal(("calculated", 8_000m), (line.GetProperty("status").GetString(), line.GetProperty("amount").GetDecimal()));
        Assert.Contains(line.GetProperty("steps").EnumerateArray(), x => x.GetString()!.Contains("pro rata", StringComparison.Ordinal));
        await r.CalculateRunAsync(run);
        var days = DateTime.DaysInMonth(r.LastMonth.Year, r.LastMonth.Month);
        var expected = decimal.Round(60_000m * 20m / days, 4, MidpointRounding.AwayFromZero) - 8_000m; // four places, as the engine keeps an amount without a rounding rule: a month of 31 days shows it (R-3220)
        var ready = await r.DetailAsync(id);
        Assert.Equal(expected, ready.GetProperty("result").GetProperty("net").GetDecimal()); // the run recovers it through the policy's bond component, never around the engine
        Assert.True(LineOf(ready, "bond_recovery")!.Value.GetProperty("inRun").GetBoolean());

        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        var waiting = await _h.PostAsync(r.Hr, $"{Bonds}/{bond}/waiver-request", new { reason = "TEST too late" }, Ct); // sent: nothing may change the amount any more
        Assert.True(waiting.Status == HttpStatusCode.Conflict && waiting.Body.Contains("errors.hrm.bond.in_settlement", StringComparison.Ordinal), waiting.Body);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);

        Assert.Equal("recovered", await StatusOfAsync(bond));
        Assert.Equal(8_000m, await _h.ScalarAsync<decimal>("select recovered_amount from hrm.training_bonds where id = $1", Ct, bond));
        var again = await _h.PostAsync(r.Hr, $"{Bonds}/{bond}/waiver-request", new { reason = "TEST after" }, Ct);
        Assert.True(again.Status == HttpStatusCode.Conflict, again.Body);
    }

    [Fact]
    public async Task FR_HRM_LND_06_a_full_rule_bond_recovers_the_whole_amount_and_a_waived_bond_recovers_nothing_the_waiver_is_decided_by_somebody_else_FR_XM_32()
    {
        var (r, e, separation, lastDay, from, until) = await LeaverAsync();
        var full = await BondAsync(r, e, 5_000m, from, until, "full");
        var id = await r.OpenAsync(separation);
        Assert.Equal(5_000m, LineOf(await r.CalculateAsync(id), "bond_recovery")!.Value.GetProperty("amount").GetDecimal());

        // A reason is required; the request waits for HR; a second request is refused; the requester and the employee never decide it (the kernel's route).
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, $"{Bonds}/{full}/waiver-request", new { reason = " " }, Ct)).Status);
        var asked = await _h.PostAsync(r.Hr, $"{Bonds}/{full}/waiver-request", new { reason = "TEST goodwill" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, $"{Bonds}/{full}/waiver-request", new { reason = "TEST again" }, Ct)).Status);
        Assert.Equal("active", await StatusOfAsync(full));
        var own = await r.DecideAsync("hrm.bond_waiver", full, r.Hr);
        Assert.True(own.Status is HttpStatusCode.Forbidden or HttpStatusCode.Conflict or HttpStatusCode.BadRequest, own.Body);
        Assert.Equal("active", await StatusOfAsync(full));

        var approver = await _h.UserAsync(Ct, null, "hr_admin");
        var decided = await r.DecideAsync("hrm.bond_waiver", full, approver);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        Assert.Equal("waived", await StatusOfAsync(full));
        Assert.Equal(approver, await _h.ScalarAsync<Guid>("select waived_by from hrm.training_bonds where id = $1", Ct, full));
        Assert.True(await _h.ScalarAsync<bool>("select waiver_instance_id is null from hrm.training_bonds where id = $1", Ct, full));

        // The settlement worked out again has no bond line and is not stopped by the waived bond.
        Assert.Null(LineOf(await r.CalculateAsync(id), "bond_recovery"));
        var run = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        await r.CalculateRunAsync(run);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);

        // A rejected waiver leaves the bond active and free to ask again.
        var (r2, e2, _, _, from2, until2) = await LeaverAsync();
        var other = await BondAsync(r2, e2, 1_000m, from2, until2, "full");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r2.Hr, $"{Bonds}/{other}/waiver-request", new { reason = "TEST no" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r2.DecideAsync("hrm.bond_waiver", other, await _h.UserAsync(Ct, null, "hr_admin"), "reject")).Status);
        Assert.Equal("active", await StatusOfAsync(other));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r2.Hr, $"{Bonds}/{other}/waiver-request", new { reason = "TEST again" }, Ct)).Status);
        Assert.Equal(lastDay, lastDay);
    }

    [Fact]
    public async Task FR_XM_29_a_settlement_with_an_active_bond_and_no_bond_line_cannot_be_sent_until_it_is_worked_out_again()
    {
        var (r, e, separation, _, from, until) = await LeaverAsync();
        var id = await r.OpenAsync(separation);
        Assert.Null(LineOf(await r.CalculateAsync(id), "bond_recovery")); // no bond yet: no line (nothing pretends to be zero)
        var run = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        await r.CalculateRunAsync(run);
        var bond = await BondAsync(r, e, 2_000m, from, until, "full"); // a bond made after the calculation

        var refused = await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct);
        Assert.True(refused.Status == HttpStatusCode.Conflict && refused.Body.Contains("errors.hrm.settlement.bond_missing", StringComparison.Ordinal), refused.Body);
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.final_settlements set status = 'submitted' where id = $1", Ct, id));
            Assert.Equal("ck_final_settlements_bond_recovery", ex.ConstraintName);
        }

        var worked = LineOf(await r.CalculateAsync(id), "bond_recovery")!.Value;
        Assert.True(worked.GetProperty("amount").GetDecimal() == 2_000m, worked.ToString());
        Assert.Equal(HttpStatusCode.Accepted, (await r.RecalculateRunAsync(run)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal("active", await StatusOfAsync(bond)); // only the lock closes it
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(r.Hr, Bonds, new { employmentId = e, amount = 1m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" }, Ct)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // X4: the sign-in stands on another employment of the same person
    public async Task FR_HRM_LND_06_FR_XM_32_nobody_enters_or_waives_a_bond_of_their_own(bool elsewhere)
    {
        var (r, e, _, _, from, until) = await LeaverAsync();
        var bond = await BondAsync(r, e, 3_000m, from, until, "full");
        var own = await _h.UserAsync(Ct, null, "hr_admin");
        await _h.LinkAsync(e, own, elsewhere, Ct);
        var entered = await _h.PostAsync(own, Bonds, new { employmentId = e, amount = 1m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, BondRules.OwnBond), (entered.Status, entered.Text("title")));
        var asked = await _h.PostAsync(own, $"{Bonds}/{bond}/waiver-request", new { reason = "mine" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, BondRules.OwnBond), (asked.Status, asked.Text("title")));

        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Hr, $"{Bonds}/{bond}/waiver-request", new { reason = "TEST goodwill" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await r.DecideAsync("hrm.bond_waiver", bond, own)).Status);
        Assert.Equal("active", await StatusOfAsync(bond));
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync("hrm.bond_waiver", bond, await _h.UserAsync(Ct, null, "hr_admin"))).Status);
    }

    [Fact]
    public async Task FR_HRM_LND_06_GHR_06_FR_XM_32_only_holders_of_the_right_enter_bonds_amounts_need_the_salary_class_nobody_binds_themselves_and_input_is_checked()
    {
        var (r, e, _, _, from, until) = await LeaverAsync();
        var plain = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, Bonds, new { employmentId = e, amount = 1m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" }, Ct)).Status);
        foreach (var bad in new object[]
        {
            new { employmentId = e, amount = 0m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" },
            new { employmentId = e, amount = 1.00001m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" },
            new { employmentId = e, amount = 1m, currencyCode = "PK", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "full" },
            new { employmentId = e, amount = 1m, currencyCode = "PKR", obligationFrom = Iso(until), obligationUntil = Iso(from), recoveryRule = "full" },
            new { employmentId = e, amount = 1m, currencyCode = "PKR", obligationFrom = Iso(from), obligationUntil = Iso(until), recoveryRule = "none" },
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(r.Hr, Bonds, bad, Ct)).Status);
        }

        var bond = await BondAsync(r, e, 3_000m, from, until, "full");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(r.Hr, $"{Bonds}/{bond}/recovery", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, $"{Bonds}/{bond}/recovery", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(plain, $"{Bonds}/{bond}/waiver-request", new { reason = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Hr, $"{Bonds}/{Guid.NewGuid()}/recovery", Ct)).Status);
        var amountIsOff = await _h.ScalarAsync<long>("select count(*) from hrm.training_bonds where id = $1 and bond_amount = 3000", Ct, bond);
        Assert.Equal(1, amountIsOff);

        // S1.93 (R-2840): a masked amount is not shown.
        var masked = await _h.UserAsync(Ct);
        await _h.AssignAsync(masked, await _h.RoleAsync(Ct, ["hrm.training_bonds.read", "hrm.training_bonds.manage", "hrm.employments.read"], [("*", "all")], [("*", "class:salary", "masked")]), null, r.Today.AddDays(-1), null, Ct);
        var bonds = await _h.GetAsync(masked, $"{Bonds}?employmentId={e}", Ct);
        Assert.True(bonds.Status == HttpStatusCode.OK, bonds.Body);
        Assert.Contains(bond.ToString(), bonds.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("3000", Erp.IntegrationTests.Web.Answers.WithoutIds(bonds.Body), StringComparison.Ordinal);
        Assert.DoesNotContain("3000", Erp.IntegrationTests.Web.Answers.WithoutIds((await _h.GetAsync(masked, $"{Bonds}/{bond}/recovery", Ct)).Body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_LND_06_the_daily_job_fulfils_a_bond_whose_obligation_has_ended_and_leaves_a_running_one()
    {
        var (r, e, _, _, _, _) = await LeaverAsync();
        var today = r.Today;
        var ended = await BondAsync(r, e, 1_000m, today.AddMonths(-13), today.AddDays(-1), "full");
        var running = await BondAsync(r, e, 1_000m, today.AddMonths(-1), today.AddMonths(11), "pro_rata");
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var worker = rig.Worker();
        await rig.QueueAsync("hrm.training_daily", ct: Ct);
        await rig.RunUntilIdleAsync(worker, Ct);
        Assert.Equal("fulfilled", await StatusOfAsync(ended));
        Assert.Equal("active", await StatusOfAsync(running));
    }

    /// <summary>B166 (G34, R-3876): the shipped HR administrator enters a bond and reads what leaving would cost; every look is logged, and no other amount of a salary opens with it.</summary>
    [Fact]
    public async Task G34_FR_HRM_LND_06_GHR_06_the_shipped_HR_role_reads_the_amounts_of_bonds_and_no_other_salary_amount()
    {
        var (r, e, _, _, from, until) = await LeaverAsync();
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var bond = await BondAsync(r, e, 12_000m, from, until, "pro_rata", hr);
        Task<long> LooksAsync() => _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.training_bonds'", Ct, hr);
        var before = await LooksAsync();

        var list = await _h.GetAsync(hr, $"{Bonds}?employmentId={e}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Contains("12000", list.Body, StringComparison.Ordinal);
        var recovery = await _h.GetAsync(hr, $"{Bonds}/{bond}/recovery?lastWorkingDay={Iso(from.AddMonths(4).AddDays(-1))}", Ct);
        Assert.Equal(8_000m, recovery.Json.GetProperty("amount").GetDecimal());
        Assert.True(await LooksAsync() >= before + 2);

        // The salary itself stays closed: the page of the pay and the generated read of the same person.
        foreach (var url in new[] { $"/api/hrm/employments/{e}/compensation", $"/api/hrm/compensation-lines?limit=200", $"/api/hrm/compensation-assignments?limit=200" })
        {
            Assert.DoesNotContain("60000", Erp.IntegrationTests.Web.Answers.WithoutIds((await _h.GetAsync(hr, url, Ct)).Body), StringComparison.Ordinal);
        }

        // A line manager reads no amount of a bond.
        var manager = await _h.UserAsync(Ct, null, "line_manager");
        Assert.DoesNotContain("12000", Erp.IntegrationTests.Web.Answers.WithoutIds((await _h.GetAsync(manager, $"{Bonds}?employmentId={e}", Ct)).Body), StringComparison.Ordinal);
    }
}
