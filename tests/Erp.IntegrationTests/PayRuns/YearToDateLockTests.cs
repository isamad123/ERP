using System.Net;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compliance.Returns;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Payslips;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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
    private static readonly string[] Types = ["permanent", "consultant"];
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

    /// <summary>
    /// Review of the lock check, E1 (R-2149): a run that pays nothing taxed is worked out after the salary run. Locked before it, it says nothing about the month (0 and 0) and sends nobody back, so the year
    /// to date is that of the run locked last, not of the one worked out last. Locked after it, it is sent back once and then holds the month.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FR_HRM_PAY_28_FR_HRM_PAY_29_FR_HRM_CPL_05_S183b_an_untaxed_run_worked_out_last_never_hides_the_month_from_the_year_to_date(bool untaxedLockedFirst)
    {
        var s = await StageAsync(taxedBonus: false);
        var month = s.T.Periods[0];
        var employee = await EmployeeAsync(s);
        var regular = await CalculatedAsync(s, month.Id);
        var untaxed = await BonusRunAsync(s, month, employee);
        Assert.Equal((0m, 0m), await ToDateAsync(untaxed, employee));
        await ApprovedAsync(s, regular);
        await ApprovedAsync(s, untaxed);
        if (untaxedLockedFirst)
        {
            await LockAsync(s, untaxed);
            await LockAsync(s, regular);
        }
        else
        {
            await LockAsync(s, regular);
            await SentBackAsync(await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{untaxed}/lock", null, Ct), untaxed, employee);
            await RecalculatedAsync(s, untaxed, fresh: true);
            await ApprovedAsync(s, untaxed);
            await LockAsync(s, untaxed);
        }

        // By hand: 100,000 taxed 2,500; the 120,000 paid beside it carry no tax flag. The payslips of both runs say so (one rule: payslip, history and phone read it here), and a certificate would.
        foreach (var run in new[] { regular, untaxed })
        {
            var toDate = await InCustomerScopeAsync(async sp =>
            {
                var db = sp.GetRequiredService<HrmDbContext>();
                var slip = await db.Set<PayResult>().AsNoTracking().FirstAsync(r => r.PayRunId == run && r.EmploymentId == employee, Ct);
                return await new PayslipYtd(db).TotalsAsync(slip, await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == slip.PayPeriodId, Ct), Ct);
            });
            Assert.Equal((220_000m, 100_000m, 2_500m), (toDate.Gross, toDate.TaxableIncomeYtd, toDate.TaxYtd));
        }

        Assert.Empty(await InCustomerScopeAsync(sp => CertificateTaxCheck.DifferingAsync(sp.GetRequiredService<HrmDbContext>(), s.T.Rig.Company, s.T.TaxYear, null, Ct)));

        // The next month's tax report takes the same result as the tax before it: 5,000 to date, 2,500 of this month.
        var next = await CalculatedAsync(s, s.T.Periods[1].Id);
        await ApprovedAsync(s, next);
        await LockAsync(s, next);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.pay_reports.read", "hrm.pay_results.read", "hrm.pay_runs.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        var report = await _h.GetAsync(reader, $"/api/hrm/payroll-reports/tax_summary?runId={next}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var row = Assert.Single(report.Json.GetProperty("rows").EnumerateArray());
        Assert.Equal((5_000m, 2_500m), (row.GetProperty("taxYtd").GetDecimal(), row.GetProperty("taxThisPeriod").GetDecimal()));
        Assert.Equal(2_500m, report.Json.GetProperty("totals").GetProperty("taxThisPeriod").GetDecimal());
    }

    /// <summary>
    /// Review of S1.83b, L6: two employments of one person in one month, the second paid once more by a run locked later. The figures of the first are exactly its payslips, so it gets its certificate,
    /// and so does the second, whose last result counts both. A month of the first corrected afterwards still holds its certificate back.
    /// </summary>
    [Fact]
    public async Task FR_HRM_CPL_05_FR_HRM_EMP_13_S183d_a_later_run_of_another_employment_in_the_same_month_does_not_hold_a_right_certificate_back()
    {
        var s = await StageAsync();
        var (month, next) = (s.T.Periods[0], s.T.Periods[1]);
        var main = await EmployeeAsync(s);
        var second = await EmployeeAsync(s, besides: main);
        var regular = await CalculatedAsync(s, month.Id);
        await ApprovedAsync(s, regular);
        await LockAsync(s, regular);
        var bonus = await BonusRunAsync(s, month, second);
        await ApprovedAsync(s, bonus);
        await LockAsync(s, bonus);

        Assert.Equal((100_000m, 2_500m), await ToDateAsync(regular, main));
        Task<HashSet<Guid>> DifferingAsync() =>
            InCustomerScopeAsync(sp => CertificateTaxCheck.DifferingAsync(sp.GetRequiredService<HrmDbContext>(), s.T.Rig.Company, s.T.TaxYear, null, Ct));
        Assert.Empty(await DifferingAsync());

        // The next month counts both employments. Then the first one's first month is reversed: that is its own money, so both are named.
        var after = await CalculatedAsync(s, next.Id);
        await ApprovedAsync(s, after);
        await LockAsync(s, after);
        Assert.Empty(await DifferingAsync());
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, regular, main);
        await HeldAsync(await _h.PostAsync(s.Preparer, $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST paid by mistake" }, Ct));
        Assert.Equal([main, second], (await DifferingAsync()).OrderBy(e => e == second));
    }

    /// <summary>Review of the lock check, E2: the second month was worked out with somebody's first month in it, which its still open run then left out.</summary>
    [Fact]
    public async Task FR_HRM_PAY_28_S183b_a_run_that_counted_somebody_an_earlier_open_run_left_out_since_is_sent_back()
    {
        var s = await StageAsync();
        var (employee, colleague) = (await EmployeeAsync(s), await EmployeeAsync(s));
        var first = await CalculatedAsync(s, s.T.Periods[0].Id);
        var second = await CalculatedAsync(s, s.T.Periods[1].Id);
        Assert.Equal((200_000m, 5_000m), await ToDateAsync(second, employee));
        await ApprovedAsync(s, second);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        var left = await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{first}/flags/resolve", new { action = "exclude", employmentIds = new[] { employee }, reason = "TEST paid by hand" }, Ct);
        Assert.True(left.Status == HttpStatusCode.OK, left.Body);
        await SentBackAsync(await _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{second}/lock", null, Ct), second, employee);

        await RecalculatedAsync(s, second, fresh: true);
        await ApprovedAsync(s, second);
        await LockAsync(s, second);
        Assert.Equal(100_000m, (await ToDateAsync(second, employee)).Income);
        Assert.Equal((200_000m, 5_000m), await ToDateAsync(second, colleague));
    }

    /// <summary>Review of the lock check, E3: a reversal is being written while the next month, which counted the result, is locked. The lock waits for it and then sees it.</summary>
    [Fact]
    public async Task FR_XM_27_FR_HRM_PAY_28_S183b_a_lock_waits_for_a_reversal_that_is_being_approved_and_is_sent_back()
    {
        var s = await StageAsync();
        var employee = await EmployeeAsync(s);
        var first = await CalculatedAsync(s, s.T.Periods[0].Id);
        await ApprovedAsync(s, first);
        await LockAsync(s, first);
        var second = await CalculatedAsync(s, s.T.Periods[1].Id);
        await ApprovedAsync(s, second);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, first, employee);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), $"/api/hrm/pay-results/{result}/reverse", new { reason = "TEST keyed wrong" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_manager");

        // The rendezvous: the test holds the result, so the reversal stops in the middle; the lock starts only then.
        Task<Answer> reversal, locking;
        await using (var gate = await _h.OwnerAsync(null, Ct))
        {
            await using var tx = await gate.BeginTransactionAsync(Ct);
            await AccessHarness.ExecAsync(gate, "select 1 from hrm.pay_results where id = $1 for no key update", Ct, result);
            reversal = _h.PostAsync(approver, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "Agreed" }, Ct);
            await using (var watch = await _h.OwnerAsync(null, Ct))
            {
                async Task WaitingAsync(int count, Task task)
                {
                    while (!task.IsCompleted && await AccessHarness.ScalarAsync<long>(watch, "select count(*) from pg_stat_activity where datname = current_database() and cardinality(pg_blocking_pids(pid)) > 0", Ct) < count)
                    {
                        await Task.Delay(50, Ct);
                    }
                }

                await WaitingAsync(1, reversal);
                locking = _h.PostAsync(s.T.Rig.Manager, $"{Runs}/{second}/lock", null, Ct);
                await WaitingAsync(2, locking);
            }

            await tx.CommitAsync(Ct);
        }

        Assert.True((await reversal).Status == HttpStatusCode.OK, (await reversal).Body);
        await SentBackAsync(await locking, second, employee);
    }

    // ------------------------------------------------------------------ support

    private async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }

    private sealed record Stage(TaxRig T, Guid Policy, Guid Preparer);

    private async Task<Stage> StageAsync(bool taxedBonus = true)
    {
        var t = await TaxTestSupport.RigAsync(_h, fx);
        await t.Rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var start = t.Periods[0].Start;
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, t.Rig.Company, start);
        var (_, rate) = await TaxTestSupport.SingleAsync(_h, t.Rig.Company, start, "rate", 0.10m);
        await TaxTestSupport.RuleAsync(_h, t.Rig, slab, irregular: new { kinds = new object[] { new { kind = "test_bonus", treatment = "separate_rate", rateTable = rate } }, arrearsOfEarlierYear = new { treatment = "in_month" } });
        var from = start.AddDays(-400);
        var bonus = taxedBonus
            ? await TaxTestSupport.IrregularComponentAsync(t, "test_bonus")
            : (await t.Rig.ComponentAsync("earning", 2, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { } }, oneTime: true)).Id;
        var (policy, _) = await _h.ActivePolicyAsync(t.Rig.Hr, t.Rig.Company, "bonus", new
        {
            bonusKind = "annual", basis = "percent_of_component", percent = 120, runKind = "off_cycle", componentCode = await CodeOfAsync(bonus), basisComponentCode = await CodeOfAsync(t.Basic),
        }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(t.Rig.Hr, t.Rig.Company, "bonus", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Types }]))).Status);
        var live = await _h.PostAsync(t.Rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = t.Rig.Company, overrideReason = "test company, not fully set up" }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
        return new Stage(t, policy, await _h.UserAsync(Ct, null, "payroll_manager"));
    }

    private Task<string> CodeOfAsync(Guid component) => _h.ScalarAsync<string>("select code from hrm.pay_components where id = $1", Ct, component);

    private Task<string> NumberAsync(Guid employment) => _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, employment);

    /// <summary>100,000 a month from before the tax year, paid in cash.</summary>
    private async Task<Guid> EmployeeAsync(Stage s, Guid? besides = null)
    {
        var hired = s.T.Periods[0].Start.AddDays(-30);
        var employment = besides is { } main ? await SecondEmploymentAsync(s, main, hired) : await s.T.Rig.HireAsync(hired);
        await s.T.Rig.PayAsync(employment, s.T.Structure, hired, (s.T.Basic, 100_000m));
        var cash = new { action = "add", paymentMode = "cash", splitKind = "remainder", priority = 1, validFrom = PayRunRig.Iso(hired) };
        var added = await _h.PostAsync(s.T.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { cash }, reason = "payment", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return employment;
    }

    /// <summary>A second employment of the same person beside the first, as a consultant of the same company and pay group.</summary>
    private async Task<Guid> SecondEmploymentAsync(Stage s, Guid main, DateOnly hired)
    {
        await s.T.Rig.SettingAsync("hrm.employments.concurrent_allowed", true);
        var made = await _h.PostAsync(s.T.Rig.Hr, "/api/hrm/employments", new
        {
            personId = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, main), companyId = s.T.Rig.Company, employeeType = "consultant", concurrent = true, joiningDate = PayRunRig.Iso(hired),
            assignment = new { orgUnitId = s.T.Rig.Place.OrgUnit, branchId = s.T.Rig.Place.Branch, title = "Adviser", payGroupId = s.T.Rig.Group },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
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
