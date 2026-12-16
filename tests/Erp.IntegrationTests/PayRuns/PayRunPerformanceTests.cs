using System.Diagnostics;
using System.Globalization;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Performance of the payroll calculation (slice S1.35 Build item 10; GHR-01, FR-HRM-PAY-34: 10,000 employees in under 15 minutes; CR-093 S1.35b detail).
/// A customer of its own with a synthetic company: one employee hired and paid through the API on a structure of ten components (a fixed basic, four
/// percentages, two formulas, two fixed deductions and a one-time component; from S1.36b also an income tax component with a TEST ONLY slab table and tax rule, R-410), copied by SQL to <see cref="Employees"/> employees (1,000 in the normal
/// suite; <c>ERP_PAY_PERF_EMPLOYEES=10000</c>, and <c>ERP_PAY_PERF_LANES</c> for another number of lanes, for the measured runs of the evidence, <c>docs/performance/S1.35b-payroll-calculation.md</c>). The real
/// job calculates them in its default lanes and chunks through the real worker. The budget is the 10,000-employee target scaled linearly (90 seconds for
/// 1,000), checked on the run's own projection, and the scaling is compared with baselines in the same run (first calculations of one employee, twice, and of a
/// fifth of the employees in three other pay groups, review S1.35b finding 5 and review 2 finding 4): each further employee of the full run may cost at most twice what it costs in
/// the fifth, the one-employee run's fixed cost taken off both, so a calculation that grows faster than the number of employees fails whatever the machine's speed. Memory: the managed heap after the run stays bounded (the calculation keeps one chunk at a time).
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
public sealed class PayRunPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly int Employees = int.TryParse(Environment.GetEnvironmentVariable("ERP_PAY_PERF_EMPLOYEES"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 100 ? n : 1_000;
    private static readonly int? Lanes = int.TryParse(Environment.GetEnvironmentVariable("ERP_PAY_PERF_LANES"), NumberStyles.None, CultureInfo.InvariantCulture, out var l) && l is >= 1 and <= 8 ? l : null;
    private static readonly TimeSpan Target = TimeSpan.FromMinutes(15);
    private const int TargetEmployees = 10_000;
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForLoadAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task GHR_01_FR_HRM_PAY_34_a_synthetic_company_with_ten_components_calculates_within_the_budget_of_10000_employees_in_15_minutes()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: Lanes);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var items = new List<(Guid, int, decimal?, decimal?)> { (basic.Id, 1, null, null) };
        foreach (var (order, percent) in new[] { (2, 40m), (3, 10m), (4, 5m), (5, 2.5m) })
        {
            items.Add(((await rig.ComponentAsync("earning", order, PayRunRig.Version(from, "percent_of", "calendar_days", [basic.Id]))).Id, order, null, percent));
        }

        items.Add(((await rig.ComponentAsync("earning", 6, PayRunRig.Version(from, "formula", formula: $"round({basic.Code} * 0.08 / $period_days * $paid_days, 2)"))).Id, 6, null, null));
        items.Add(((await rig.ComponentAsync("earning", 7, PayRunRig.Version(from, "formula", formula: $"if($paid_days >= 15, min({basic.Code} * 0.05, 5000), 0)"))).Id, 7, null, null));
        items.Add(((await rig.ComponentAsync("deduction", 8, PayRunRig.Version(from, "fixed"))).Id, 8, 750m, null));
        items.Add(((await rig.ComponentAsync("deduction", 9, PayRunRig.Version(from, "fixed"))).Id, 9, 300m, null));
        items.Add(((await rig.ComponentAsync("earning", 10, PayRunRig.Version(from, "manual"), oneTime: true)).Id, 10, null, null));
        // S1.36b (R-410): an income tax component worked out by the tax calculator from a TEST ONLY slab table and tax rule (fictional; no statutory value), so the
        // freeze (policy resolution, year to date, tables) and the calculation of income tax are in the measured figure.
        items.Add(((await rig.ComponentAsync("deduction", 11, new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { statutory = true, income_tax = true } })).Id, 11, null, null));
        var (_, slab) = await TaxTestSupport.SlabAsync(_h, rig.Company, from);
        await TaxTestSupport.RuleAsync(_h, rig, slab);
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-60), [.. items]);
        var template = await rig.HireAsync(rig.Today.AddDays(-400));
        await rig.PayAsync(template, structure, rig.Period.Start.AddDays(-40), (basic.Id, 85_000m));

        // Two more pay groups of the same month for the baselines (review S1.35b finding 5: like with like, first calculations only): one employee (the
        // fixed cost of a request: the lock, the queue, the worker's start) and a fifth of the employees.
        var small = Math.Max(2, Employees / 5);
        var (groupB, periodB) = await GroupAsync(rig);
        var (groupC, periodC) = await GroupAsync(rig);
        var (groupD, periodD) = await GroupAsync(rig);
        var load = Stopwatch.StartNew();
        await CloneAsync(template, Employees - 1, null);
        await CloneAsync(template, small, groupB);
        await CloneAsync(template, 1, groupC);
        await CloneAsync(template, 1, groupD);
        load.Stop();
        var run = await rig.RunAsync();
        var runB = await RunOfAsync(rig, groupB, periodB);
        var runC = await RunOfAsync(rig, groupC, periodC);
        var runD = await RunOfAsync(rig, groupD, periodD);

        async Task<TimeSpan> CalculateAsync(Guid id)
        {
            var w = Stopwatch.StartNew();
            await rig.AskAsync(id);
            await rig.RunJobsAsync();
            w.Stop();
            Assert.Equal("calculated", (await rig.SummaryAsync(id)).GetProperty("status").GetString());
            return w.Elapsed;
        }

        // The fixed cost is the smaller of two one-employee calculations: the first is also the process's first run of the engine path (compilation of
        // the code and the queries), so one slow measurement no longer shrinks the baseline (review 2 of S1.35b, finding 4).
        var firstFixed = await CalculateAsync(runC);
        var fixedCost = TimeSpan.FromTicks(Math.Min(firstFixed.Ticks, (await CalculateAsync(runD)).Ticks));
        var baseline = await CalculateAsync(runB);

        // The full run: from the request (the lock first) to the last lane's end.
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var watch = Stopwatch.StartNew();
        var asked = await rig.AskAsync(run);
        await rig.RunJobsAsync();
        watch.Stop();
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        var summary = await rig.SummaryAsync(run);
        Assert.Equal("calculated", summary.GetProperty("status").GetString());
        Assert.Equal(Employees, summary.GetProperty("employeeCount").GetInt32());

        // Every employee has the template's result (same data) and a trace.
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(distinct net) from hrm.pay_results where pay_run_id = $1", Ct, run));
        Assert.Equal((long)Employees, await _h.ScalarAsync<long>("select count(*) from hrm.pay_traces t join hrm.pay_results r on r.id = t.result_id where r.pay_run_id = $1", Ct, run));
        Assert.Equal(Employees * 10L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_result_lines l join hrm.pay_results r on r.id = l.result_id where r.pay_run_id = $1", Ct, run)); // nine and the income tax line (S1.36b)
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(distinct tax_ytd) from hrm.pay_results where pay_run_id = $1 and tax_ytd > 0", Ct, run));

        // The cost of each further employee in the full run and in the fifth, the one-employee run's fixed cost taken off both.
        var perEmployee = watch.Elapsed / Employees;
        var marginal = (watch.Elapsed - fixedCost) / (Employees - 1);
        var baseMarginal = (baseline - fixedCost) / (small - 1);
        var projected = perEmployee * TargetEmployees;
        var traceBytes = await _h.ScalarAsync<long>("select sum(pg_column_size(t.trace)) from hrm.pay_traces t join hrm.pay_results r on r.id = t.result_id where r.pay_run_id = $1", Ct, run);
        var snapshotBytes = await _h.ScalarAsync<long>("select sum(pg_column_size(snapshot)) from hrm.pay_run_employees where pay_run_id = $1", Ct, run);
        var report = string.Join("\n",
            $"S1.35b payroll calculation (with S1.36b income tax), {Employees} employees, ten components and income tax, lanes {asked.GetProperty("lanes").GetInt32()}, hrm.pay.chunk_size not changed by the test",
            $"machine: {Environment.ProcessorCount} logical processors, {Environment.OSVersion}, .NET {Environment.Version}",
            $"load (SQL copy) {load.Elapsed.TotalSeconds:0.0} s",
            $"calculation {watch.Elapsed.TotalSeconds:0.0} s = {perEmployee.TotalMilliseconds:0.00} ms per employee; projected for {TargetEmployees}: {projected.TotalMinutes:0.0} min (target {Target.TotalMinutes} min)",
            $"baselines (first calculations): 1 employee {fixedCost.TotalSeconds:0.0} s (the smaller of {firstFixed.TotalSeconds:0.0} s and the second); {small} employees {baseline.TotalSeconds:0.0} s; each further employee {baseMarginal.TotalMilliseconds:0.00} ms against {marginal.TotalMilliseconds:0.00} ms in the full run",
            $"managed heap of the test process before {heapBefore / 1048576.0:0.0} MiB, after {heapAfter / 1048576.0:0.0} MiB; peak working set {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0:0} MiB",
            $"stored: snapshots {snapshotBytes / 1024.0 / Employees:0.0} KiB per employee, traces {traceBytes / 1024.0 / Employees:0.0} KiB per employee");
        TestContext.Current.SendDiagnosticMessage(report);
        if (Environment.GetEnvironmentVariable("ERP_PAY_PERF_REPORT") is { Length: > 0 } reportFile)
        {
            await File.WriteAllTextAsync(reportFile, report, Ct); // the measured runs' evidence (docs/performance)
        }
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s135b-perf-{Employees}.txt"), report, Ct);

        // S1.75a (FR-HRM-PAY-36): the what-if simulation of the same run, a 10% raise over every stored snapshot (two calculations each, no writes), in batches of the service.
        var simulator = await _h.UserAsync(Ct);
        await _h.AssignAsync(simulator, await _h.RoleAsync(Ct, ["hrm.pay.simulate", "hrm.pay.results.read", "hrm.pay_runs.read", "hrm.pay_run_employees.read", "hrm.pay_results.read", "hrm.employments.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, rig.Today.AddDays(-1), null, Ct);
        var rowsBefore = await _h.ScalarAsync<long>("select count(*) from hrm.pay_results", Ct);
        var simulation = Stopwatch.StartNew();
        var simulated = await _h.PostAsync(simulator, "/api/hrm/pay/whatif", new { runId = run, changes = new[] { new { kind = "raise", percent = 10m } } }, Ct);
        simulation.Stop();
        Assert.True(simulated.Status == System.Net.HttpStatusCode.OK, simulated.Body);
        var simulatedSummary = simulated.Json.GetProperty("summary");
        Assert.Equal((Employees, Employees, 0), (simulatedSummary.GetProperty("employees").GetInt32(), simulatedSummary.GetProperty("changed").GetInt32(), simulatedSummary.GetProperty("incomplete").GetInt32()));
        Assert.Equal(500, simulated.Json.GetProperty("people").GetArrayLength()); // the biggest movers only; the totals cover everybody
        Assert.Equal(rowsBefore, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results", Ct)); // nothing written
        var simulationPerEmployee = simulation.Elapsed / Employees;
        report += string.Join("\n", "",
            $"what-if simulation (S1.75a), a 10% raise over the same {Employees} snapshots, two calculations each and no writes: {simulation.Elapsed.TotalSeconds:0.0} s = {simulationPerEmployee.TotalMilliseconds:0.00} ms per employee; projected for {TargetEmployees}: {(simulationPerEmployee * TargetEmployees).TotalMinutes:0.0} min; answer {simulated.Body.Length / 1024.0:0} KiB");
        TestContext.Current.SendDiagnosticMessage(report);
        if (Environment.GetEnvironmentVariable("ERP_PAY_PERF_REPORT") is { Length: > 0 } reportFile2)
        {
            await File.WriteAllTextAsync(reportFile2, report, Ct);
        }

        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s135b-perf-{Employees}.txt"), report, Ct);
        Assert.True(simulationPerEmployee * TargetEmployees < Target, report);
        Assert.True(projected < Target, report);
        Assert.True(marginal <= baseMarginal * 2 + TimeSpan.FromMilliseconds(1), "the calculation grows faster than the number of employees:\n" + report);
        Assert.True(heapAfter - heapBefore < 512L * 1048576, "memory is not bounded:\n" + report);
    }

    /// <summary>A pay group of the rig's company with the periods of the rig's month, and that month's period.</summary>
    private async Task<(Guid Group, Guid Period)> GroupAsync(PayRunRig rig)
    {
        var group = await _h.PostAsync(rig.Manager, "/api/hrm/pay-groups", new { companyId = rig.Company, code = PayRunRig.Code("PG"), nameI18n = new { en = "Baseline group", ur = "بنیادی گروپ" }, frequency = "monthly", taxYearStartMonth = 7 }, Ct);
        Assert.True(group.Status == System.Net.HttpStatusCode.Created, group.Body);
        var id = group.Json.GetProperty("id").GetGuid();
        var taxYear = rig.Period.Start.Month >= 7 ? rig.Period.Start.Year : rig.Period.Start.Year - 1;
        Assert.Equal(System.Net.HttpStatusCode.Created, (await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{id}/periods/generate", new { taxYear }, Ct)).Status);
        return (id, await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, id, rig.Period.Start));
    }

    private async Task<Guid> RunOfAsync(PayRunRig rig, Guid group, Guid period)
    {
        var created = await _h.PostAsync(rig.Manager, PayRunRig.Runs, new { payGroupId = group, payPeriodId = period }, Ct);
        Assert.True(created.Status == System.Net.HttpStatusCode.Created, created.Body);
        return created.Json.GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Copies of the template employee (person, employment, assignment, compensation row and lines) with new keys, as the services wrote them; in another pay
    /// group when one is given.
    /// </summary>
    private async Task CloneAsync(Guid template, int copies, Guid? payGroup)
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var statements = new[]
        {
            $"""
            insert into hrm.persons
            select r.* from hrm.persons t, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.persons, to_jsonb(t) || jsonb_build_object('id', md5('{tag}p' || g)::uuid, 'person_no', 'PP{tag}' || g)) r
            where t.id = (select person_id from hrm.employments where id = '{template}')
            """,
            $"""
            insert into hrm.employments
            select r.* from hrm.employments t, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.employments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}e' || g)::uuid, 'person_id', md5('{tag}p' || g)::uuid, 'employee_no', 'PE{tag}' || g, 'user_ref', null, 'previous_employment_id', null)) r
            where t.id = '{template}'
            """,
            $"""
            insert into hrm.employment_assignments
            select r.* from hrm.employment_assignments t, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid){(payGroup is { } pg ? $" || jsonb_build_object('pay_group_id', '{pg}'::uuid)" : string.Empty)}) r
            where t.employment_id = '{template}'
            """,
            $"""
            insert into hrm.compensation_assignments
            select r.* from hrm.compensation_assignments t, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.compensation_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}c' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid)) r
            where t.employment_id = '{template}'
            """,
            $"""
            insert into hrm.compensation_lines
            select r.* from hrm.compensation_lines t join hrm.compensation_assignments c on c.id = t.assignment_id, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.compensation_lines, to_jsonb(t) || jsonb_build_object('id', md5('{tag}l' || g || t.id::text)::uuid, 'assignment_id', md5('{tag}c' || g)::uuid)) r
            where c.employment_id = '{template}'
            """,
            "analyze hrm.persons, hrm.employments, hrm.employment_assignments, hrm.compensation_assignments, hrm.compensation_lines",
        };
        await using var connection = await _h.OwnerAsync(null, Ct);
        foreach (var sql in statements)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 900 };
            await command.ExecuteNonQueryAsync(Ct);
        }

        Assert.True(await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where structure_id = (select structure_id from hrm.compensation_assignments where employment_id = $1)", Ct, template) >= copies + 1);
    }
}
