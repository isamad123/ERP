using System.Diagnostics;
using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Performance of the stages after the calculation (slice S1.38b, review S1.38a finding 8; GHR-01: payroll for 10,000 employees in under 15 minutes). A customer of
/// its own with a synthetic company: one employee hired and paid through the API (a fixed basic, two percentages, a fixed deduction) with a payout account, copied by
/// SQL to <see cref="Employees"/> employees with accounts of their own (1,000 in the normal suite; <c>ERP_PAY_PERF_EMPLOYEES=10000</c> for the measured run of the
/// evidence, <c>docs/performance/S1.38b-payroll-stages.md</c>). The previous month is calculated and locked as the comparison run; the month is then calculated,
/// validated (with the change warning on, so every employee is compared), its variance report read, sent for review, approved and locked through the real API, the
/// real workflow and the real worker. Each stage is timed; the budget is the 15-minute target for the calculation and every stage together, scaled linearly.
/// </summary>
[Collection(TenancyGroup.Name)]
[Trait("Suite", "Performance")]
public sealed class PayRunStagesPerformanceTests(TenancyFixture fx) : IAsyncLifetime
{
    private static readonly int Employees = int.TryParse(Environment.GetEnvironmentVariable("ERP_PAY_PERF_EMPLOYEES"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 100 ? n : 1_000;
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
    public async Task GHR_01_FR_HRM_PAY_10_validation_variance_review_approval_and_lock_of_10000_employees_fit_the_payroll_budget()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        await rig.SettingAsync("hrm.pay.variance_threshold_percent", 10m);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var house = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "percent_of", "calendar_days", [basic.Id]));
        var transport = await rig.ComponentAsync("earning", 3, PayRunRig.Version(from, "percent_of", "calendar_days", [basic.Id]));
        var deduction = await rig.ComponentAsync("deduction", 4, PayRunRig.Version(from, "fixed"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (house.Id, 2, null, 40m), (transport.Id, 3, null, 10m), (deduction.Id, 4, 750m, null));
        var template = await rig.HireAsync(rig.Today.AddDays(-400));
        await rig.PayAsync(template, structure, rig.Period.Start.AddDays(-90), (basic.Id, 85_000m));
        await AccountAsync(rig, template);
        var load = Stopwatch.StartNew();
        await CloneAsync(template, Employees - 1);
        load.Stop();

        // The comparison run: the previous month, calculated and locked (its lock is not what is measured here).
        var previousStart = rig.Period.Start.AddMonths(-1);
        var taxYear = previousStart.Month >= 7 ? previousStart.Year : previousStart.Year - 1;
        if (await _h.ScalarAsync<long>("select count(*) from hrm.pay_periods where pay_group_id = $1 and tax_year = $2", Ct, rig.Group, taxYear) == 0)
        {
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(rig.Manager, $"/api/hrm/pay-groups/{rig.Group}/periods/generate", new { taxYear }, Ct)).Status);
        }

        var previous = await rig.RunAsync(await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, rig.Group, previousStart));
        await rig.AskAsync(previous);
        await rig.RunJobsAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, previous);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, previous);

        var approver = await _h.UserAsync(Ct, null, "payroll_approver"); // before the review: the route's step is the payroll approvers'
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = rig.Company, overrideReason = "test company, not fully set up" }, Ct)).Status);
        var run = await rig.RunAsync();
        var times = new List<(string Stage, TimeSpan Time)>();
        async Task<T> TimedAsync<T>(string stage, Func<Task<T>> action)
        {
            var w = Stopwatch.StartNew();
            var answer = await action();
            w.Stop();
            times.Add((stage, w.Elapsed));
            return answer;
        }

        await TimedAsync("calculation", async () =>
        {
            await rig.AskAsync(run);
            await rig.RunJobsAsync();
            return true;
        });
        Assert.Equal("calculated", (await rig.SummaryAsync(run)).GetProperty("status").GetString());
        var validated = await TimedAsync("validation", () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct));
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        Assert.Equal(Employees, validated.Json.GetProperty("employees").GetInt32());
        var variance = await TimedAsync("variance report (largest 200)", () => _h.GetAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/variance", Ct));
        Assert.True(variance.Status == HttpStatusCode.OK, variance.Body);
        Assert.Equal(Employees, variance.Json.GetProperty("total").GetInt32());
        var reviewed = await TimedAsync("review", () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/review", new { }, Ct));
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
            order by t.created_at desc limit 1
            """, Ct, run, approver);
        var approved = await TimedAsync("approval", () => _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct));
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        var locked = await TimedAsync("lock and finalize", () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/lock", null, Ct));
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.finalized' and aggregate_id = $1", Ct, run));
        Assert.Equal((long)Employees, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status = 'locked'", Ct, run));

        var total = times.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Time);
        var projected = total / Employees * TargetEmployees;
        var report = string.Join("\n", new[]
        {
            $"S1.38b payroll stages, {Employees} employees, four components, change warning on, one approval",
            $"machine: {Environment.ProcessorCount} logical processors, {Environment.OSVersion}, .NET {Environment.Version}",
            $"load (SQL copy) {load.Elapsed.TotalSeconds:0.0} s",
        }.Concat(times.Select(t => $"{t.Stage}: {t.Time.TotalSeconds:0.0} s ({t.Time.TotalMilliseconds / Employees:0.00} ms per employee)"))
         .Append($"all stages {total.TotalSeconds:0.0} s; projected for {TargetEmployees}: {projected.TotalMinutes:0.0} min (target {Target.TotalMinutes} min)"));
        TestContext.Current.SendDiagnosticMessage(report);
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s138b-perf-{Employees}.txt"), report, Ct);
        Assert.True(projected < Target, report);
    }

    /// <summary>S1.82a (review L6): 200 people in the normal suite; <c>ERP_PAY_PERF_EMPLOYEES</c> for the measured run (<c>docs/performance/S1.82a-early-salary.md</c>).</summary>
    private static readonly int EarlyEmployees = Employees == 1_000 ? 200 : Employees;

    [Fact]
    [Trait("ChangeRequest", "CR-201")]
    public async Task GHR_01_CR_201_an_early_salary_run_for_everybody_and_the_month_end_that_balances_it_fit_the_payroll_budget()
    {
        // Everybody is paid 80% on the 15th of a month (CR-201's case: Eid, all staff). One earning counts worked days, so every day left of the month is read from the shift plan.
        var today = DateOnly.FromDateTime(_h.Clock.UtcNow.UtcDateTime);
        _h.Clock.Advance(new DateTimeOffset(new DateOnly(today.Year, today.Month, 15).AddMonths(-1).ToDateTime(new TimeOnly(12, 0)), TimeSpan.FromHours(5)) - _h.Clock.UtcNow);
        var rig = await PayRunRig.CreateAsync(_h, fx, thisMonth: true);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var daily = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "formula", formula: "$worked_days * 100"));
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (daily.Id, 2, null, null));
        object Plain() => new { validFrom = PayRunRig.Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { } };
        var payment = await rig.ComponentAsync("earning", 80, Plain(), oneTime: true);
        var recovery = await rig.ComponentAsync("deduction", 81, Plain(), oneTime: true);
        var template = await rig.HireAsync(rig.Today.AddDays(-400));
        await rig.PayAsync(template, structure, rig.Period.Start.AddDays(-90), (basic.Id, 85_000m));
        await AccountAsync(rig, template);
        await CloneAsync(template, EarlyEmployees - 1);
        await _h.ExecAsync("update hrm.pay_groups set early_release_enabled = true where id = $1", Ct, rig.Group); // the held switch has its own test (EarlySalaryTests)
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(rig.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = rig.Company, overrideReason = "test company, not fully set up" }, Ct)).Status);
        var times = new List<(string Stage, TimeSpan Time)>();
        async Task<Answer> TimedAsync(string stage, HttpStatusCode expected, Func<Task<Answer>> action)
        {
            var w = Stopwatch.StartNew();
            var answer = await action();
            times.Add((stage, w.Elapsed));
            Assert.True(answer.Status == expected, stage + ": " + answer.Body);
            return answer;
        }

        async Task StagesAsync(string name, Guid run)
        {
            var w = Stopwatch.StartNew();
            await rig.AskAsync(run);
            await rig.RunJobsAsync();
            times.Add((name + " calculation", w.Elapsed));
            var validated = await TimedAsync(name + " validation", HttpStatusCode.OK, () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/validate", null, Ct));
            Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
            await TimedAsync(name + " review", HttpStatusCode.Accepted, () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/review", new { }, Ct));
            var task = await _h.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending'", Ct, run);
            await TimedAsync(name + " approval", HttpStatusCode.OK, () => _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct));
            await TimedAsync(name + " lock", HttpStatusCode.OK, () => _h.PostAsync(rig.Manager, $"{PayRunRig.Runs}/{run}/lock", null, Ct));
        }

        var made = await TimedAsync("early creation", HttpStatusCode.Created, () => _h.PostAsync(rig.Manager, PayRunRig.Runs, new
        {
            payGroupId = rig.Group, payPeriodId = rig.Period.Id, kind = "early_salary",
            earlySalary = new { releaseDate = PayRunRig.Iso(rig.Today), sharePercent = 80, reason = "TEST", paymentComponentId = payment.Id, recoveryComponentId = recovery.Id, unitIds = new[] { rig.Place.OrgUnit } },
        }, Ct));
        var early = made.Json.GetProperty("id").GetGuid();
        await StagesAsync("early", early);
        Assert.Equal((long)EarlyEmployees, await _h.ScalarAsync<long>("select count(*) from hrm.early_salary_releases where pay_run_id = $1 and status = 'released'", Ct, early));

        // Month end: every person's early payment is taken off (nobody worked a recorded day here, so 80% of 85,000 + 100 a day is 68,000 and more).
        _h.Clock.Reset();
        var regular = await rig.RunAsync();
        await StagesAsync("month end", regular);
        Assert.Equal(0m, await _h.ScalarAsync<decimal>("select sum(t.amount) from hrm.early_salary_transactions t join hrm.early_salary_releases r on r.id = t.release_id where r.pay_run_id = $1", Ct, early));

        var total = times.Aggregate(TimeSpan.Zero, (sum, t) => sum + t.Time);
        var projected = total / EarlyEmployees * TargetEmployees;
        var report = string.Join("\n", new[] { $"S1.82a early salary for everybody and its month end, {EarlyEmployees} employees, an earning by worked days, {Environment.ProcessorCount} logical processors, .NET {Environment.Version}" }
            .Concat(times.Select(t => $"{t.Stage}: {t.Time.TotalSeconds:0.0} s ({t.Time.TotalMilliseconds / EarlyEmployees:0.00} ms per employee)"))
            .Append($"all stages {total.TotalSeconds:0.0} s; projected for {TargetEmployees}: {projected.TotalMinutes:0.0} min (target {Target.TotalMinutes} min for each run)"));
        TestContext.Current.SendDiagnosticMessage(report);
        await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), $"s182a-perf-{EarlyEmployees}.txt"), report, Ct);
        Assert.True(projected < Target * 2, report);
    }

    private async Task AccountAsync(PayRunRig rig, Guid employment)
    {
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, 'PERFBANK', '{"en":"Perf Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        }

        var bank = await _h.ScalarAsync<Guid>("select id from ref.banks where code = 'PERFBANK'", Ct);
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = bank, accountTitle = "Salary account", iban = "PK36SCBL0000001123456702", splitKind = "remainder",
            validFrom = PayRunRig.Iso(rig.Today.AddDays(-400)),
        };
        var added = await _h.PostAsync(rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
    }

    /// <summary>
    /// Copies of the template employee (person, employment, assignment, compensation row and lines, payout account) with new keys, as the services wrote them; each
    /// copy's account has blind indexes of its own, so no two employees share an account (no duplicate flag).
    /// </summary>
    private async Task CloneAsync(Guid template, int copies)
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
                 lateral jsonb_populate_record(null::hrm.employment_assignments, to_jsonb(t) || jsonb_build_object('id', md5('{tag}a' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid)) r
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
            $"""
            insert into hrm.employee_bank_accounts
            select r.* from hrm.employee_bank_accounts t, generate_series(1, {copies}) g,
                 lateral jsonb_populate_record(null::hrm.employee_bank_accounts, to_jsonb(t) || jsonb_build_object('id', md5('{tag}b' || g)::uuid, 'employment_id', md5('{tag}e' || g)::uuid,
                     'iban_hmac', '\x' || md5('{tag}i' || g), 'account_number_hmac', case when t.account_number_hmac is null then null else '\x' || md5('{tag}n' || g) end)) r
            where t.employment_id = '{template}'
            """,
            "analyze hrm.persons, hrm.employments, hrm.employment_assignments, hrm.compensation_assignments, hrm.compensation_lines, hrm.employee_bank_accounts",
        };
        await using var connection = await _h.OwnerAsync(null, Ct);
        foreach (var sql in statements)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection) { CommandTimeout = 900 };
            await command.ExecuteNonQueryAsync(Ct);
        }
    }
}
