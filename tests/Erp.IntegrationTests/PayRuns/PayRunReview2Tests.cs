using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Tests asked by the second review of S1.35b (`docs/reviews/S1.35b-review-2.md`, finding 3) for fixes of the first review that had none: one lane only
/// sweeps (low 7), <c>IJobRequests</c> refuses another requester and an unlicensed job (low 8), an employee left incomplete is retried from a fresh snapshot
/// (low 9), and the result lines a provider stored are released on the incomplete and the exclusion paths (R-182, <c>IPayResultLineRelease</c>). FR-HRM-PAY-34
/// (the job), FR-HRM-PAY-31 (snapshots), FR-HRM-PAY-07 (inputs). The company's date is the harness clock's in Asia/Karachi.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayRunReview2Tests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Employees employed all month on a fixed basic, with a one-time component the test provider pays into.</summary>
    private async Task<(PayRunRig Rig, Guid Run, List<Guid> Employees, Guid Extra)> SetUpAsync(int count, int? chunk = null, int? lanes = null)
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, chunk, lanes);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var extra = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "manual"), oneTime: true);
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-60), (basic.Id, 1, null, null), (extra.Id, 2, null, null));
        var employees = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var employment = await rig.HireAsync(rig.Today.AddDays(-400));
            await rig.PayAsync(employment, structure, rig.Period.Start.AddDays(-40), (basic.Id, 30_000m + (i * 1_000m)));
            employees.Add(employment);
        }

        return (rig, await rig.RunAsync(), employees, extra.Id);
    }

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

    // ------------------------------------------------------------------ low 7: one lane sweeps

    [Fact]
    public async Task Review_2_S135b_3_FR_HRM_PAY_34_only_the_lane_that_recorded_the_sweep_sweeps_and_a_restarted_other_lane_waits()
    {
        var (rig, run, _, _) = await SetUpAsync(4, chunk: 2, lanes: 2);
        var asked = await rig.AskAsync(run);
        Assert.Equal(2, asked.GetProperty("lanes").GetInt32());
        var request = asked.GetProperty("requestId").GetGuid();
        var lanes = asked.GetProperty("jobRunIds").EnumerateArray().Select(j => j.GetGuid()).ToList();
        var rounding = await _h.ScalarAsync<string>("select e->>'roundingMode' from hrm.pay_runs r, jsonb_array_elements(r.stage_log) e where r.id = $1 and e->>'stage' = 'calculation_requested'", Ct, run);
        var decimals = await _h.ScalarAsync<int>("select (e->>'currencyDecimals')::int from hrm.pay_runs r, jsonb_array_elements(r.stage_log) e where r.id = $1 and e->>'stage' = 'calculation_requested'", Ct, run);

        // The lanes' finish, called as each lane would call it before any chunk ran (every employee still waits), then again as after a restart.
        async Task<PayFinish> FinishAsync(int lane) => await InCustomerScopeAsync(async sp =>
        {
            var calculator = sp.GetRequiredService<PayCalculator>();
            var lr = new PayCalculationRequest(run, request, lane, 2, true, rounding, decimals);
            var ctx = await calculator.ContextAsync(lr, Ct);
            return await calculator.FinishAsync(ctx!, lr, lanes[lane], rig.Manager, Ct);
        });

        Assert.Equal(PayFinish.Pending, await FinishAsync(0)); // lane 1 not done yet
        Assert.Equal(PayFinish.Sweep, await FinishAsync(1));   // the last lane done records the sweep
        Assert.Equal(PayFinish.Pending, await FinishAsync(0)); // lane 0 restarted: not the sweeping lane
        Assert.Equal(PayFinish.Sweep, await FinishAsync(1));   // lane 1 restarted: sweeps again
        var sweeps = await _h.ScalarAsync<long>("select count(*) from hrm.pay_runs r, jsonb_array_elements(r.stage_log) e where r.id = $1 and e->>'stage' = 'sweep'", Ct, run);
        Assert.Equal(1L, sweeps);
        Assert.Equal(lanes[1].ToString(), await _h.ScalarAsync<string>("select e->>'jobRunId' from hrm.pay_runs r, jsonb_array_elements(r.stage_log) e where r.id = $1 and e->>'stage' = 'sweep'", Ct, run));

        // The lanes this test stood in for are cancelled (nothing was calculated).
        var cancel = await _h.PostAsync(rig.Manager, $"{Runs}/{run}/cancel-calculation", null, Ct);
        Assert.True(cancel.Status == HttpStatusCode.OK, cancel.Body);
        Assert.Equal(2L, await _h.ScalarAsync<long>("select count(*) from job.runs where id = any($1) and status = 'cancelled'", Ct, lanes.ToArray()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
    }

    // ------------------------------------------------------------------ low 8: IJobRequests checks the requester and the licence

    private sealed record Actor(Guid UserId) : ICurrentActor;

    private sealed record FixedLicence(LicenceSnapshot Value) : ICurrentLicence
    {
        public LicenceSnapshot Licence => Value;
    }

    [Fact]
    public async Task Review_2_S135b_3_FR_KRN_JOB_02_a_job_request_is_refused_for_another_requester_and_for_an_unlicensed_job()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var parameters = JsonSerializer.SerializeToElement(new { pay_run_id = Guid.NewGuid().ToString() });
        var before = await _h.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.payroll_calculate' and r.company_id = $1", Ct, rig.Company);

        var outcome = await InCustomerScopeAsync(async sp =>
        {
            var real = sp.GetRequiredService<ICurrentLicence>();
            IJobRequests As(Guid user, ICurrentLicence licence) => ActivatorUtilities.CreateInstance<JobRequests>(sp, new Actor(user), licence);
            var request = new JobRequest(PayrollCalculateJob.JobCode, rig.Company, parameters, rig.Manager);

            // Another person than the caller, and the caller under a licence without the job's feature: both refused before anything is written.
            var other = await Assert.ThrowsAsync<InvalidOperationException>(() => As(rig.Hr, real).QueueAsync(request, null, Ct));
            var unlicensed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                As(rig.Manager, new FixedLicence(LicenceSnapshot.None(rig.Today, "Asia/Karachi"))).QueueAsync(request, null, Ct));

            // The caller under the real licence is queued (positive control), in a transaction the test rolls back.
            var source = sp.GetRequiredService<ITenantConnectionProvider>().DataSource;
            await using var c = (NpgsqlConnection)await source.OpenConnectionAsync(Ct);
            await using var tx = await c.BeginTransactionAsync(Ct);
            var queued = await As(rig.Manager, real).QueueAsync(request, tx, Ct);
            await tx.RollbackAsync(Ct);
            return (other.Message, unlicensed.Message, queued);
        });

        Assert.Contains("caller", outcome.Item1, StringComparison.Ordinal);
        Assert.Contains("not licensed", outcome.Item2, StringComparison.Ordinal);
        Assert.NotEqual(Guid.Empty, outcome.queued);
        Assert.Equal(before, await _h.ScalarAsync<long>("select count(*) from job.runs r join job.definitions d on d.id = r.definition_id where d.code = 'hrm.payroll_calculate' and r.company_id = $1", Ct, rig.Company));
    }

    // ------------------------------------------------------------------ low 9 and R-182: incomplete employees, released lines

    [Fact]
    public async Task Review_2_S135b_3_FR_HRM_PAY_31_an_employee_left_incomplete_releases_the_lines_and_is_retried_from_a_fresh_snapshot()
    {
        var (rig, run, employees, extra) = await SetUpAsync(3);
        var ledger = new LineLedger(extra, employees);
        await rig.AskAsync(run);
        await rig.RunJobsAsync(ledger.Register);
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        var x = employees[1];
        var first = ledger.Lines[x];
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where id = $1", Ct, first));

        // The provider now gives the employee an amount for a component that does not exist: a fresh recalculation leaves them incomplete. The line the
        // provider stored is released before it is removed, and the earlier result is gone (never a stale result).
        ledger.Broken[x] = true;
        await rig.AskAsync(run, "recalculate", new { employmentIds = new[] { x }, freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync(ledger.Register);
        Assert.Contains(first, ledger.Released);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where id = $1", Ct, first));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, x));
        Assert.Equal("error", await _h.ScalarAsync<string>("select status from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, x));
        Assert.NotEqual("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());

        // The cause is fixed; a recalculation that asks for stored snapshots still builds a fresh one for the incomplete employee (its stored snapshot holds
        // the bad input), so they are calculated; the others keep their stored snapshots.
        ledger.Broken[x] = false;
        var stored = await _h.ScalarAsync<string>("select encode(snapshot_hash, 'hex') from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employees[0]);
        await rig.AskAsync(run, "recalculate", new { freshSnapshot = false, acceptOpenItems = true });
        await rig.RunJobsAsync(ledger.Register);
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, x));
        Assert.NotEqual(first, ledger.Lines[x]);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where id = $1", Ct, ledger.Lines[x]));
        Assert.Equal(stored, await _h.ScalarAsync<string>("select encode(snapshot_hash, 'hex') from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employees[0]));
    }

    [Fact]
    public async Task Review_2_S135b_3_FR_HRM_PAY_34_an_employee_excluded_as_not_eligible_releases_the_lines_and_the_other_group_names_its_own()
    {
        var (rig, run, employees, extra) = await SetUpAsync(3);
        var ledger = new LineLedger(extra, employees);
        await rig.AskAsync(run);
        await rig.RunJobsAsync(ledger.Register);
        var moved = employees[2];
        var old = ledger.Lines[moved];

        // The employee moves to a second pay group from before the period (written directly, as a backdated change); run A's recalculation excludes them.
        var group = await _h.PostAsync(rig.Manager, "/api/hrm/pay-groups", new { companyId = rig.Company, code = PayRunRig.Code("PG"), nameI18n = new { en = "Other group", ur = "دوسرا گروپ" }, frequency = "monthly", taxYearStartMonth = 7 }, Ct);
        Assert.True(group.Status == HttpStatusCode.Created, group.Body);
        var other = group.Json.GetProperty("id").GetGuid();
        var taxYear = rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1;
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{other}/periods/generate", new { taxYear }, Ct)).Status);
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $1 where employment_id = $2", Ct, other, moved);
        await rig.AskAsync(run, "recalculate", new { employmentIds = new[] { employees[0] }, freshSnapshot = true, acceptOpenItems = true });
        await rig.RunJobsAsync(ledger.Register);
        Assert.Equal("excluded", await _h.ScalarAsync<string>("select status from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, moved));
        Assert.Contains(old, ledger.Released);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines where id = $1", Ct, old));

        // Run B of the other group calculates the employee; the provider is handed run B's own line.
        var periodB = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, other, rig.Period.Start);
        var runB = await _h.PostAsync(rig.Manager, Runs, new { payGroupId = other, payPeriodId = periodB }, Ct);
        Assert.True(runB.Status == HttpStatusCode.Created, runB.Body);
        var runBId = runB.Json.GetProperty("id").GetGuid();
        await rig.AskAsync(runBId);
        await rig.RunJobsAsync(ledger.Register);
        Assert.NotEqual(old, ledger.Lines[moved]);
        Assert.Equal(runBId, await _h.ScalarAsync<Guid>("select r.pay_run_id from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where l.id = $1", Ct, ledger.Lines[moved]));
    }
}

/// <summary>What the test provider was told: the last result line named for each employee and every line released; and who gets a bad input.</summary>
internal sealed class LineLedger(Guid component, IReadOnlyCollection<Guid> employees)
{
    public Guid Component { get; } = component;

    public IReadOnlyCollection<Guid> Employees { get; } = employees;

    public ConcurrentDictionary<Guid, Guid> Lines { get; } = new();

    public ConcurrentBag<Guid> Released { get; } = [];

    public ConcurrentDictionary<Guid, bool> Broken { get; } = new();

    public void Register(IServiceCollection services)
    {
        services.AddSingleton(this);
        services.AddScoped<IPayInputProvider, LineRecordingProvider>();
    }
}

/// <summary>
/// A test-only provider that stores result line ids as S1.41's loan provider does: it pays 100 into the one-time component for each of its employees
/// (or into a component that does not exist for a "broken" one), records the line each result names and the lines released before removal.
/// </summary>
internal sealed class LineRecordingProvider(LineLedger ledger) : IPayInputProvider, IPayResultLineRelease
{
    public string Code => "test_lines";

    public Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PayInputItem>>([.. request.EmploymentIds.Where(ledger.Employees.Contains).Select(e =>
            new PayInputItem(e, Code, "test", null, ComponentId: ledger.Broken.GetValueOrDefault(e) ? Guid.CreateVersion7() : ledger.Component, Amount: 100m))]);

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken)
    {
        foreach (var item in consumed.Items.Where(i => i.Item.Provider == Code && i.ResultLineId is not null))
        {
            ledger.Lines[consumed.EmploymentId] = item.ResultLineId!.Value;
        }

        return Task.CompletedTask;
    }

    public Task ReleaseAsync(IReadOnlyCollection<Guid> resultLineIds, CancellationToken cancellationToken)
    {
        foreach (var id in resultLineIds)
        {
            ledger.Released.Add(id);
        }

        return Task.CompletedTask;
    }
}
