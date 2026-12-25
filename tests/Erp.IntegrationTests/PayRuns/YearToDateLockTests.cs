using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// The tax year to date at the lock of a pay run (S1.83b, R-2129; FR-HRM-PAY-28, FR-HRM-CPL-05, FR-XM-32) through the real API, the real job, the real approvals and a real PostgreSQL: a run whose results do not
/// hold another run locked, reopened or reversed since is sent back with the people concerned, and locks once it was calculated again; two locks at one moment follow each other. <b>Every table, rule and
/// number is FICTIONAL and for tests only</b> (AS-4): 100,000 a month taxed 2,500 by the slabs, a bonus of 120% of it taxed apart at 10%.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class YearToDateLockTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private const string Changed = "errors.hrm.pay.run.year_to_date_changed";
    private static readonly string[] Permanent = ["permanent"];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task FR_HRM_PAY_28_FR_HRM_CPL_05_S183b_a_run_worked_out_beside_one_locked_since_is_sent_back_naming_the_people_and_locks_after_a_calculation_with_fresh_data()
    {
        var s = await StageAsync();
        var month = s.T.Periods[0];
        var (withBonus, colleague) = (await EmployeeAsync(s), await EmployeeAsync(s));
        var regular = await CalculatedAsync(s, month.Id);
        var bonus = await BonusRunAsync(s, month, withBonus);
        await ApprovedAsync(s, regular);
        await ApprovedAsync(s, bonus);
        await LockAsync(s, bonus);

        // Both were worked out before either was locked: neither holds the other. The regular run is sent back for the one person concerned, not for the colleague.
        var refused = await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct);
        await SentBackAsync(refused, regular, withBonus);
        Assert.DoesNotContain(await NumberAsync(colleague), refused.Body, StringComparison.Ordinal);

        // Calculated again from the figures it already had, it is still not right; with fresh data it is, and it locks: the check cannot send a run back for ever.
        await RecalculatedAsync(s, regular, fresh: false);
        await ApprovedAsync(s, regular);
        await SentBackAsync(await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct), regular, withBonus);
        await RecalculatedAsync(s, regular, fresh: true);
        await ApprovedAsync(s, regular);
        await LockAsync(s, regular);
        Assert.Equal((220_000m, 14_500m), await ToDateAsync(regular, withBonus));
        Assert.Equal((100_000m, 2_500m), await ToDateAsync(regular, colleague));

        // The next month, worked out after both, locks at once.
        var next = await CalculatedAsync(s, s.T.Periods[1].Id);
        await ApprovedAsync(s, next);
        await LockAsync(s, next);
        Assert.Equal((320_000m, 17_000m), await ToDateAsync(next, withBonus));
    }

    [Fact]
    public async Task FR_HRM_PAY_28_S183b_two_runs_locked_at_the_same_moment_follow_each_other_and_only_the_first_is_locked()
    {
        var s = await StageAsync();
        var month = s.T.Periods[0];
        var employee = await EmployeeAsync(s);
        var regular = await CalculatedAsync(s, month.Id);
        var bonus = await BonusRunAsync(s, month, employee);
        await ApprovedAsync(s, regular);
        await ApprovedAsync(s, bonus);

        // The rendezvous: the test holds the period, both locks reach it and wait, then both go on together.
        Answer[] answers;
        await using (var gate = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await gate.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(gate, "select 1 from hrm.pay_periods where id = $1 for no key update", Ct, month.Id);
            var both = new[] { regular, bonus }.Select(run => _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).ToArray();
            await using (var watch = await _h.OwnerAsync(null, Ct))
            {
                // Each waits inside the database: one for the test's transaction, the other behind it.
                while (await AccessHarness.ScalarAsync<long>(watch, "select count(*) from pg_stat_activity where datname = current_database() and cardinality(pg_blocking_pids(pid)) > 0", Ct) < 2)
                {
                    Assert.DoesNotContain(both, t => t.IsCompleted);
                    await Task.Delay(50, Ct);
                }
            }

            await tx.CommitAsync(Ct);
            answers = await Task.WhenAll(both);
        }

        var first = answers[0].Status == HttpStatusCode.OK ? 0 : 1;
        var runs = new[] { regular, bonus };
        Assert.True(answers[first].Status == HttpStatusCode.OK, answers[0].Body + answers[1].Body);
        await SentBackAsync(answers[1 - first], runs[1 - first], employee);
        await RecalculatedAsync(s, runs[1 - first], fresh: true);
        await ApprovedAsync(s, runs[1 - first]);
        await LockAsync(s, runs[1 - first]);
        Assert.Equal((220_000m, 14_500m), await ToDateAsync(runs[1 - first], employee));
    }

    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_28_S183b_a_run_that_counted_a_result_reversed_or_a_run_reopened_since_is_sent_back_too()
    {
        var s = await StageAsync();
        var (first, second) = (s.T.Periods[0], s.T.Periods[1]);
        var employee = await EmployeeAsync(s);
        var firstRun = await CalculatedAsync(s, first.Id);
        await ApprovedAsync(s, firstRun);
        await LockAsync(s, firstRun);

        // The second month counted the first, whose result is then reversed.
        var regular = await CalculatedAsync(s, second.Id);
        Assert.Equal((200_000m, 5_000m), await ToDateAsync(regular, employee));
        await ApprovedAsync(s, regular);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, firstRun, employee);
        await HeldAsync(await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST keyed wrong" }, Ct));
        await SentBackAsync(await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct), regular, employee);

        // A bonus run of the second month is locked, counted by the regular run, and then reopened.
        var bonus = await BonusRunAsync(s, second, employee);
        await ApprovedAsync(s, bonus);
        await LockAsync(s, bonus);
        await RecalculatedAsync(s, regular, fresh: true);
        Assert.Equal(220_000m, (await ToDateAsync(regular, employee)).Income);
        await ApprovedAsync(s, regular);
        await HeldAsync(await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"{Runs}/{bonus}/reopen", new { reason = "TEST bonus too high" }, Ct));
        await SentBackAsync(await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{regular}/lock", null, Ct), regular, employee);

        // Calculated again without the reopened run it locks; the reopened run then holds it.
        await RecalculatedAsync(s, regular, fresh: true);
        await ApprovedAsync(s, regular);
        await LockAsync(s, regular);
        await RecalculatedAsync(s, bonus, fresh: true);
        await ApprovedAsync(s, bonus);
        await LockAsync(s, bonus);
        Assert.Equal(220_000m, (await ToDateAsync(bonus, employee)).Income);
    }

    // ------------------------------------------------------------------ support

    private sealed record Stage(TaxRig T, Guid Policy, Guid Preparer);

    private async Task<Stage> StageAsync()
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        await t.Rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var start = t.Periods[0].Start;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, t.Rig.Company, start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, t.Rig, slab, irregular: new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate } }, arrearsOfEarlierYear = new { treatment = "in_month" } });
        var bonus = await TaxTestSupport.IrregularComponentAsync(t, "test_bonus");
        var from = start.AddDays(-400);
        var (policy, _) = await _h.ActivePolicyAsync(t.Rig.Hr, t.Rig.Company, "bonus", new
        {
            bonusKind = "annual", basis = "percent_of_component", percent = 120, runKind = "off_cycle", componentCode = await CodeOfAsync(bonus), basisComponentCode = await CodeOfAsync(t.Basic),
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(t.Rig.Hr, t.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]))).Status);
        var live = await _h.PostAsync(t.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = t.Rig.Company }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
        return new Stage(t, policy, await _h.UserAsync(Ct, null, "payroll_manager"));
    }

    private Task<string> CodeOfAsync(Guid component) => _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, component);

    private Task<string> NumberAsync(Guid employment) => _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);

    /// <summary>100,000 a month from before the tax year, paid in cash.</summary>
    private async Task<Guid> EmployeeAsync(Stage s)
    {
        var hired = s.T.Periods[0].Start.AddDays(-30);
        var employment = await s.T.Rig.HireAsync(hired);
        await s.T.Rig.PayAsync(employment, s.T.Structure, hired, (s.T.Basic, 100_000m));
        var cash = new { action = "add", paymentMode = "cash", splitKind = "remainder", priority = 1, validFrom = PayRunRig.Iso(hired) };
        var added = await _h.PostAsync(s.T.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { cash }, reason = "payment", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    private async Task<Guid> CalculatedAsync(Stage s, Guid period)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var run = await s.T.Rig.RunAsync(period);
        await s.T.Rig.AskAsync(run);
        await s.T.Rig.RunJobsAsync();
        Assert.Equal("calculated", await StatusAsync(run));
        return run;
    }

    private async Task RecalculatedAsync(Stage s, Guid run, bool fresh)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await s.T.Rig.AskAsync(run, "recalculate", new { freshSnapshot = fresh, acceptOpenItems = true });
        await s.T.Rig.RunJobsAsync();
        Assert.Equal("calculated", await StatusAsync(run));
    }

    /// <summary>A bonus run of the month for the one person: the batch released by HR, everybody else left out, calculated.</summary>
    private async Task<Guid> BonusRunAsync(Stage s, Period month, Guid employment)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var others = await _h.ScalarAsync<Guid[]>("select coalesce(array_agg(id), '{}') from hrm.employments where company_id = $1 and id <> $2", Ct, s.T.Rig.Company, employment);
        await HeldAsync(await _h.PostAsync(s.Preparer, "/api/hrm/bonus-batches", new { policyId = s.Policy, payPeriodId = month.Id, asOf = PayRunRig.Iso(month.End), excludedEmploymentIds = others }, Ct), s.T.Rig.Hr);
        var run = await _h.ScalarAsync<Guid>("select id from hrm.pay_runs where pay_period_id = $1 and kind = 'bonus'", Ct, month.Id);
        await s.T.Rig.AskAsync(run);
        await s.T.Rig.RunJobsAsync();
        Assert.Equal("calculated", await StatusAsync(run));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
        return run;
    }

    /// <summary>A change that waits for a second person, approved by one.</summary>
    private async Task HeldAsync(Answer asked, Guid? by = null)
    {
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approved = await _h.PostAsync(by ?? await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    private async Task ApprovedAsync(Stage s, Guid run)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var validated = await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);
        Assert.Equal("approved", await StatusAsync(run));
    }

    private async Task LockAsync(Stage s, Guid run)
    {
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var locked = await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
    }

    /// <summary>The lock was refused for the year to date: the run is back at calculated, the answer and the run's log say how many people and the answer who.</summary>
    private async Task SentBackAsync(Answer refused, Guid run, Guid employment)
    {
        Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Body);
        Assert.Equal(Changed, refused.Json.GetProperty("title").GetString());
        Assert.Equal(1, refused.Json.GetProperty("yearToDateChanged").GetInt32());
        Assert.Equal([await NumberAsync(employment)], refused.Json.GetProperty("employeeNumbers").EnumerateArray().Select(n => n.GetString()!).ToList());
        Assert.Equal([employment], refused.Json.GetProperty("employmentIds").EnumerateArray().Select(n => n.GetGuid()).ToList());
        Assert.Equal("calculated", await StatusAsync(run));
        Assert.Equal($"lock_refused|{Changed}|1", await _h.ScalarAsync<string>("select (stage_log -> -1 ->> 'stage') || '|' || (stage_log -> -1 ->> 'cause') || '|' || (stage_log -> -1 ->> 'yearToDateChanged') from hrm.pay_runs where id = $1", Ct, run));
    }

    private Task<string> StatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    private async Task<(decimal Income, decimal Tax)> ToDateAsync(Guid run, Guid employment) => (
        await _h.ScalarAsync<decimal>("select taxable_income_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment),
        await _h.ScalarAsync<decimal>("select tax_ytd from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment));
}
