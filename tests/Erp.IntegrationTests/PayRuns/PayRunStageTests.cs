using System.Net;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Slice S1.38a through the real API pipeline, the real access engine, the real workflow engine, the real calculation job and a real PostgreSQL:
/// FR-HRM-PAY-11 (each flag on a seeded run; blocking flags stop validation until the employee is excluded; a warning accepted with a reason is a security event of
/// kind override for the FR-XM-32 exception report; validation again keeps it; recalculation clears the flags), BR-10 (no approved run with a negative net),
/// FR-HRM-PAY-12 (the variance report explains a joiner, a leaver, a revision and an input change and links each result's trace), FR-HRM-PAY-13 and FR-XM-32 (one
/// approval under the pay group's threshold, two from two different people above it; whoever prepared the run never approves; return, reject and withdraw go
/// back to calculated) and FR-HRM-PAY-10 (every stage in the stage log). The company's date is the harness clock's in Asia/Karachi; thresholds are test values.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class PayRunStageTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = PayRunRig.Runs;
    private static readonly string[] TaxKinds = ["ntn"]; // the company's list (the product names no tax identifier, R-245)
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'PAYBANK', '{"en":"Pay Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        _bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'PAYBANK'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // ------------------------------------------------------------------ flags and their resolution (PAY-11, BR-10, FR-XM-32 overrides)

    [Fact]
    public async Task FR_HRM_PAY_11_BR_10_each_flag_is_raised_blocking_flags_stop_validation_until_excluded_and_an_accepted_warning_is_an_override_with_its_reason()
    {
        var s = await StageAsync();
        await s.Rig.SettingAsync("hrm.pay.variance_threshold_percent", 10m);
        await s.Rig.SettingAsync("hrm.pay.tax_id_kinds", TaxKinds);
        var ok = await EmployeeAsync(s, 50_000m);
        var negative = await EmployeeAsync(s, 500m); // the fixed deduction of 1,000 is more than the pay
        var noBank = await EmployeeAsync(s, 50_000m, bank: false);
        var shared = NewIban();
        var dup1 = await EmployeeAsync(s, 50_000m, iban: shared);
        var dup2 = await EmployeeAsync(s, 51_000m, iban: shared);
        var noTax = await EmployeeAsync(s, 50_000m, taxId: false);
        var statutory = await EmployeeAsync(s, 50_000m);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{statutory}/statutory-registrations", new { scheme = "eobi", isApplicable = true, validFrom = PayRunRig.Iso(s.Rig.Period.Start.AddDays(-200)) }, Ct)).Status);
        var changed = await EmployeeAsync(s, 50_000m);
        var paidTwice = await EmployeeAsync(s, 50_000m);
        await BaselineAsync(s);

        // This month: a large bonus for one employee, a small one for another that a second run of the period also paid.
        await InputsAsync(s, (changed, 20_000m), (paidTwice, 1_000m));
        var run = await CalculatedAsync(s);
        await SecondRunPayingAsync(run, paidTwice, s.Bonus.Id);

        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK, validated.Body);
        Assert.False(validated.Json.GetProperty("passed").GetBoolean());
        Assert.Equal("calculated", validated.Text("status"));
        Assert.Equal(5, validated.Json.GetProperty("blocking").GetInt32());

        var flags = await FlagsAsync(s, run);
        Assert.Equal([PayFlags.NoAttendance], flags[ok]); // no attendance is processed in this company
        Assert.Contains(PayFlags.NegativeNet, flags[negative]);
        Assert.Contains(PayFlags.MissingBank, flags[noBank]);
        Assert.Contains(PayFlags.Duplicate, flags[dup1]);
        Assert.Contains(PayFlags.Duplicate, flags[dup2]);
        Assert.Contains(PayFlags.MissingTaxId, flags[noTax]);
        Assert.Contains(PayFlags.MissingStatutoryId, flags[statutory]);
        Assert.Contains(PayFlags.VarianceAboveThreshold, flags[changed]);
        Assert.Contains(PayFlags.Duplicate, flags[paidTwice]); // the same one-time component paid by another run of the period
        Assert.DoesNotContain(PayFlags.VarianceAboveThreshold, flags[noTax]);
        Assert.Equal(1, flags.Values.Count(f => f.Contains(PayFlags.MissingBank)));
        Assert.Equal(1, flags.Values.Count(f => f.Contains(PayFlags.MissingTaxId)));

        // A blocking flag is never accepted (BR-10); accepting a warning needs hrm.pay.flags.accept and a reason; the run cannot be reviewed yet.
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var blocking = await ResolveAsync(manager, run, "accept", [negative], PayFlags.NegativeNet, "Recover next month");
        Assert.Equal(HttpStatusCode.Conflict, blocking.Status);
        Assert.Equal("errors.hrm.pay.flags.blocking_not_accepted", blocking.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await ResolveAsync(s.Rig.Manager, run, "accept", [noTax], PayFlags.MissingTaxId, "Applied for")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResolveAsync(manager, run, "accept", [noTax], PayFlags.MissingTaxId, null)).Status);
        var accepted = await ResolveAsync(manager, run, "accept", [noTax], PayFlags.MissingTaxId, "NTN applied for, receipt on file");
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        Assert.Equal(HttpStatusCode.Conflict, (await ResolveAsync(manager, run, "accept", [noTax], PayFlags.MissingTaxId, "again")).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("""
            select count(*) from aud.security_events where event_type = 'hrm.pay_run.flag_accepted' and details -> 'payload' ->> 'kind' = 'override'
              and details -> 'payload' ->> 'employment_id' = $1 and details -> 'payload' ->> 'reason' = 'NTN applied for, receipt on file'
              and details -> 'payload' ->> 'permission' = 'hrm.pay.flags.accept' and actor = $2
            """, Ct, noTax.ToString(), manager.ToString()));
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);

        // Excluding the five blocking employees with a reason removes their results; the totals follow and validation passes, the acceptance kept.
        Assert.Equal(HttpStatusCode.BadRequest, (await ResolveAsync(s.Rig.Manager, run, "exclude", [negative], null, null)).Status);
        var excluded = await ResolveAsync(s.Rig.Manager, run, "exclude", [negative, noBank, dup1, dup2, paidTwice], null, "Paid by an off-cycle run after the data is fixed");
        Assert.True(excluded.Status == HttpStatusCode.OK, excluded.Body);
        Assert.Equal(4, excluded.Json.GetProperty("employeeCount").GetInt32());
        Assert.Equal(4L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
        Assert.Equal(await _h.ScalarAsync<decimal>("select sum(net) from hrm.pay_results where pay_run_id = $1", Ct, run), await _h.ScalarAsync<decimal>("select total_net from hrm.pay_runs where id = $1", Ct, run));
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.pay_inputs where employment_id = $1", Ct, paidTwice)); // its one-time input is given back
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.security_events where event_type = 'hrm.pay_run.employees_excluded' and subject = $1", Ct, "hrm.pay_run:" + run));
        var passed = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(passed.Json.GetProperty("passed").GetBoolean(), passed.Body);
        Assert.Equal("validated", passed.Text("status"));
        Assert.Contains(PayFlags.AcceptedPrefix + PayFlags.MissingTaxId, await RawFlagsAsync(run, noTax));
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.validated' and aggregate_id = $1", Ct, run));
        Assert.Equal("excluded", (await FlagsAsync(s, run, raw: true))[negative].Single());

        // Putting an excluded employee back (once their account exists) returns the run to created; calculated again it includes them and must be validated again.
        await AccountAsync(s, noBank, NewIban());
        var back = await ResolveAsync(s.Rig.Manager, run, "include", [noBank], null, null);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
        Assert.Equal("created", back.Text("status"));
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await s.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        Assert.Equal(5L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_results where pay_run_id = $1", Ct, run));
        Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());

        // A recalculation of a validated run clears its flags; it is validated again afterwards.
        await s.Rig.AskAsync(run, "recalculate", new { employmentIds = new[] { changed }, acceptOpenItems = true });
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and status <> 'excluded' and cardinality(validation_flags) > 0", Ct, run));
        await s.Rig.RunJobsAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status); // not validated
        var again = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(again.Json.GetProperty("passed").GetBoolean(), again.Body);
        var stages = await StagesAsync(run);
        Assert.Equal(["created", "validation_failed", "flags_resolved", "flags_resolved", "validated", "flags_resolved", "validated", "validated"],
            stages.Where(x => x is "created" or "validated" or "validation_failed" or "flags_resolved").ToList());
    }

    [Fact]
    public async Task FR_HRM_PAY_11_FR_HRM_PAY_13_the_readiness_checklist_says_so_until_the_payroll_checks_thresholds_and_tax_identifier_kinds_are_set()
    {
        var s = await StageAsync();
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        async Task<string?> StatusAsync()
        {
            var answer = await _h.GetAsync(officer, $"/api/hrm/pay-periods/{s.Rig.Period.Id}/readiness", Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "pay_checks_configured").GetProperty("status").GetString();
        }

        Assert.Equal("failed", await StatusAsync()); // nothing set: the checks are off (ruling Q2, R-243)
        await s.Rig.SettingAsync("hrm.pay.variance_threshold_percent", 15m);
        await s.Rig.SettingAsync("hrm.pay.tax_id_kinds", TaxKinds);
        Assert.Equal("failed", await StatusAsync());
        await s.Rig.SettingAsync("hrm.pay.dual_approval_variance_percent", 25m); // waits for a second person, as the rig's settings do
        Assert.Equal("passed", await StatusAsync());
    }

    // ------------------------------------------------------------------ variance report (PAY-12)

    [Fact]
    public async Task FR_HRM_PAY_12_GHR_06_the_variance_report_explains_a_joiner_a_leaver_a_revision_and_an_input_change_and_links_the_traces()
    {
        var s = await StageAsync();
        var steady = await EmployeeAsync(s, 50_000m);
        var revised = await EmployeeAsync(s, 50_000m);
        var input = await EmployeeAsync(s, 50_000m);
        var leaver = await EmployeeAsync(s, 50_000m);
        var baseline = await BaselineAsync(s);
        var joiner = await EmployeeAsync(s, 40_000m, joining: s.Rig.Period.Start.AddDays(5));

        var revision = await _h.PostAsync(s.Rig.Manager, $"/api/hrm/employments/{revised}/compensation", new
        {
            structureId = s.Structure, validFrom = PayRunRig.Iso(s.Rig.Period.Start.AddDays(10)), reasonCode = "increment", lines = new[] { new { componentId = s.Basic.Id, amount = 60_000m } },
        }, Ct);
        Assert.True(revision.Status == HttpStatusCode.Created, revision.Body);
        await InputsAsync(s, (input, 5_000m));
        await _h.ExecAsync("update hrm.employments set separation_date = $2 where id = $1", Ct, leaver, s.Rig.Period.Start.AddDays(14));
        var run = await CalculatedAsync(s);

        var report = await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/variance", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal(baseline, report.Json.GetProperty("compareTo").GetProperty("id").GetGuid());
        var rows = report.Json.GetProperty("employees").EnumerateArray().ToDictionary(e => e.GetProperty("employmentId").GetGuid());
        Assert.Equal(5, rows.Count);
        static List<string> Causes(JsonElement e) => [.. e.GetProperty("causes").EnumerateArray().Select(c => c.GetString()!)];
        static string? Cause(JsonElement e, Guid component) => e.GetProperty("components").EnumerateArray().Single(c => c.GetProperty("componentId").GetGuid() == component).GetProperty("cause").GetString();
        Assert.Empty(Causes(rows[steady]));
        Assert.Equal(0m, rows[steady].GetProperty("difference").GetDecimal());
        Assert.Equal([VarianceCauses.Joiner], Causes(rows[joiner]));
        Assert.Equal(JsonValueKind.Null, rows[joiner].GetProperty("previousResultId").ValueKind);
        Assert.Equal(VarianceCauses.Joiner, Cause(rows[joiner], s.Basic.Id));
        Assert.Contains(VarianceCauses.Leaver, Causes(rows[leaver]));
        Assert.True(rows[leaver].GetProperty("difference").GetDecimal() < 0m);
        Assert.Contains(VarianceCauses.Revision, Causes(rows[revised]));
        Assert.Equal(VarianceCauses.Revision, Cause(rows[revised], s.Basic.Id));
        Assert.Equal([VarianceCauses.Inputs], Causes(rows[input]));
        Assert.Equal(VarianceCauses.Inputs, Cause(rows[input], s.Bonus.Id));
        var bonus = rows[input].GetProperty("components").EnumerateArray().Single(c => c.GetProperty("componentId").GetGuid() == s.Bonus.Id);
        Assert.Equal(5_000m, bonus.GetProperty("difference").GetDecimal());
        Assert.Equal(JsonValueKind.Null, bonus.GetProperty("percent").ValueKind); // from nothing

        // The drill-down: each result's trace answers (the trace itself needs its own permission and the salary class, S1.35b).
        var trace = await _h.GetAsync(s.Rig.Manager, rows[revised].GetProperty("trace").GetString()!, Ct);
        Assert.True(trace.Status == HttpStatusCode.OK, trace.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(s.Rig.Manager, rows[revised].GetProperty("previousTrace").GetString()!, Ct)).Status);

        // Largest changes first and a limit; one employment alone; totals over every employee.
        var top = await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/variance?limit=1", Ct);
        Assert.Equal(joiner, top.Json.GetProperty("employees")[0].GetProperty("employmentId").GetGuid());
        Assert.Equal(5, top.Json.GetProperty("total").GetInt32());
        Assert.Equal(rows.Values.Sum(e => e.GetProperty("net").GetDecimal()), top.Json.GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Single((await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/variance?employmentId={input}", Ct)).Json.GetProperty("employees").EnumerateArray());

        // GHR-06: without the salary class the report is refused; the comparison run must be a locked run of the company; reading it is access-logged.
        var noSalary = await _h.UserAsync(Ct);
        await _h.AssignAsync(noSalary, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay.results.read"], [("*", "all")]), null, s.Rig.Today.AddDays(-1), null, Ct);
        var refused = await _h.GetAsync(noSalary, $"{Runs}/{run}/variance", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("errors.hrm.pay.variance.salary_class", refused.Json.GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/variance?compareTo={run}", Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/variance?compareTo={Guid.CreateVersion7()}", Ct)).Status);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_results' and action = 'view' and fields @> array['lines.amount']", Ct, s.Rig.Manager) >= 3);
    }

    // ------------------------------------------------------------------ review and approval (PAY-13, FR-XM-32)

    [Fact]
    public async Task FR_HRM_PAY_13_FR_XM_32_a_run_under_the_threshold_needs_one_approval_and_nobody_who_prepared_it_approves()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_000m);
        await EmployeeAsync(s, 60_000m);
        var run = await CalculatedAsync(s);
        var validator = await _h.UserAsync(Ct, null, "payroll_manager"); // validates, so prepares the run
        Assert.True((await _h.PostAsync(validator, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");

        var review = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { comment = "March payroll" }, Ct);
        Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        Assert.False(review.Json.GetProperty("dualApproval").GetBoolean());
        Assert.Equal("in_review", review.Text("status"));
        var document = await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/review", Ct);
        Assert.True(document.Status == HttpStatusCode.OK, document.Body);
        Assert.Equal(review.Text("documentHash"), document.Text("documentHash"));
        Assert.Equal(2, document.Json.GetProperty("document").GetProperty("employees").GetProperty("paid").GetInt32());
        Assert.DoesNotContain("50000", document.Json.GetProperty("document").GetProperty("comparison").ToString(), StringComparison.Ordinal); // no employee amount
        Assert.Contains(validator.ToString(), document.Json.GetProperty("document").GetProperty("preparedBy").ToString(), StringComparison.Ordinal);

        // The requester and the validator never approve; a recalculation is refused while the run is in review.
        Assert.Equal(0L, await _h.ScalarAsync<long>("""
            select count(*) from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_id = $1 and t.status = 'pending' and t.assignee_user_id = any($2)
            """, Ct, run, new[] { s.Rig.Manager, validator }));
        var task = await PendingTaskAsync(run, approver);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(validator, $"/api/wf/tasks/{task}/approve", new { comment = "mine too" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/recalculate", new { acceptOpenItems = true }, Ct)).Status);
        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await RunStatusAsync(run));
        Assert.Equal(["in_review", "approved"], (await StagesAsync(run)).Where(x => x is "in_review" or "approved").ToList());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.outbox_messages where event_type = 'hrm.pay_run.approved' and aggregate_id = $1 and payload -> 'approvers' ->> 0 = $2", Ct, run, approver.ToString()));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status <> 'approved'", Ct, run));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MSEC-09")]
    public async Task FR_HRM_PAY_13_FR_HRM_MSEC_09_R2690_the_request_for_a_run_of_one_person_leaves_the_total_out_and_the_run_page_has_it()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 54_321m);
        var run = await CalculatedAsync(s);
        Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var review = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        var net = await _h.ScalarAsync<decimal>("select total_net from hrm.pay_runs where id = $1", Ct, run);
        Assert.Equal(53_321m, net);

        var instance = review.Json.GetProperty("instanceId").GetGuid();

        // R-2693: the task says in words what it keeps back, and its link opens the run's own page, which has the amount.
        var task = await _h.GetAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}", Ct);
        Assert.Contains("Total net pay", task.Json.GetProperty("context").GetProperty("leftOut").EnumerateArray().Select(l => l.GetProperty("en").GetString()));
        Assert.All(task.Json.GetProperty("context").GetProperty("leftOut").EnumerateArray(), l => Assert.False(string.IsNullOrWhiteSpace(l.GetProperty("ur").GetString())));
        Assert.Equal($"/payroll/runs/{run}", task.Json.GetProperty("request").GetProperty("link").GetString());
        foreach (var (user, path) in new[] { (approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}"), (await _h.UserAsync(Ct, null, "tenant_admin"), $"/api/wf/instances/{instance}") })
        {
            var answer = await _h.GetAsync(user, path, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{path}: {answer.Body}");
            Assert.Contains("employee_count", answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"total_net\"", answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain("53321", Erp.IntegrationTests.Web.Answers.WithoutIds(answer.Body), StringComparison.Ordinal);
        }

        Assert.True(await _h.ScalarAsync<bool>("select (route_values ->> 'total_net')::numeric = $2 and not context -> 'values' ? 'total_net' from wf.workflow_instances where id = $1", Ct, instance, net));
        Assert.Contains("53321", (await _h.GetAsync(approver, $"{Runs}/{run}", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/approve", new { comment = "agreed" }, Ct)).Status);

        // Two people: the total is a group's, and the request shows it as before.
        var pair = await StageAsync();
        await EmployeeAsync(pair, 50_000m);
        await EmployeeAsync(pair, 60_000m);
        var second = await CalculatedAsync(pair);
        Assert.True((await _h.PostAsync(pair.Rig.Manager, $"{Runs}/{second}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(pair.Rig.Manager, $"{Runs}/{second}/review", new { }, Ct)).Status);
        var shown = await _h.GetAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(second, approver)}", Ct);
        Assert.Equal(108_000m, shown.Json.GetProperty("context").GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "total_net").GetProperty("value").GetDecimal());
        Assert.DoesNotContain("Total net pay", shown.Json.GetProperty("context").GetProperty("leftOut").EnumerateArray().Select(l => l.GetProperty("en").GetString()));
    }

    [Fact]
    public async Task FR_HRM_PAY_13_FR_XM_32_above_the_threshold_two_different_people_approve_and_one_person_cannot_approve_both_steps()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_000m);
        await _h.ExecAsync("update hrm.pay_groups set approval_threshold = 1000 where id = $1", Ct, s.Rig.Group); // the run's total net is far above it
        var run = await ValidatedAsync(s);
        var first = await _h.UserAsync(Ct, null, "payroll_approver");
        var second = await _h.UserAsync(Ct, null, "payroll_approver");
        var review = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(review.Json.GetProperty("dualApproval").GetBoolean(), review.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(first, $"/api/wf/tasks/{await PendingTaskAsync(run, first)}/approve", new { comment = "first" }, Ct)).Status);
        Assert.Equal("in_review", await RunStatusAsync(run));

        var step2 = await PendingTaskAsync(run, first);
        var twice = await _h.PostAsync(first, $"/api/wf/tasks/{step2}/approve", new { comment = "and second" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, twice.Status); // the workflow endpoints answer a module's refusal with 400 and its key
        Assert.Equal("errors.hrm.pay.run.second_approver_required", twice.Json.GetProperty("title").GetString());
        Assert.Equal("in_review", await RunStatusAsync(run));
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from wf.workflow_tasks where id = $1", Ct, step2)); // rolled back: still open
        var elsewhere = await _h.UserAsync(Ct, null, "payroll_approver"); // the first approver by the sign-in of another employment (R-3954)
        await _h.OnePersonAsync(first, elsewhere, Ct);
        Assert.Contains("errors.hrm.pay.run.second_approver_required", (await _h.PostAsync(elsewhere, $"/api/wf/tasks/{step2}/approve", new { comment = "and second" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Equal("in_review", await RunStatusAsync(run));

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/wf/tasks/{await PendingTaskAsync(run, second)}/approve", new { comment = "second" }, Ct)).Status);
        Assert.Equal("approved", await RunStatusAsync(run));
        var approvers = await _h.ScalarAsync<string>("select (select e -> 'approvers' from jsonb_array_elements(stage_log) e where e ->> 'stage' = 'approved')::text from hrm.pay_runs where id = $1", Ct, run);
        Assert.Contains(first.ToString(), approvers, StringComparison.Ordinal);
        Assert.Contains(second.ToString(), approvers, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FR_HRM_PAY_13_BR_10_FR_XM_32_returned_rejected_and_withdrawn_runs_go_back_to_calculated_and_a_negative_net_is_never_approved()
    {
        var s = await StageAsync();
        var employee = await EmployeeAsync(s, 50_000m);
        var run = await ValidatedAsync(s);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        await _h.AssignAsync(s.Rig.Manager, await _h.RoleAsync(Ct, ["wf.workflow_instances.read"], [("*", "all")]), null, s.Rig.Today.AddDays(-1), null, Ct); // their requests, as the baseline payroll roles
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.pay_runs where id = $1", Ct, run);

        // Returned for changes: back to calculated, the request kept with its requester; recalculated and validated, it is sent again on the same request.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/return", new { comment = "Check the overtime" }, Ct)).Status);
        Assert.Equal("calculated", await RunStatusAsync(run));
        await s.Rig.AskAsync(run, "recalculate", new { acceptOpenItems = true });
        await s.Rig.RunJobsAsync();
        Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var resent = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(resent.Status == HttpStatusCode.Accepted, resent.Body);
        Assert.Equal(instance, resent.Json.GetProperty("instanceId").GetGuid());

        // Rejected: back to calculated and the request let go.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/reject", new { comment = "Wrong period" }, Ct)).Status);
        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_runs where id = $1 and workflow_instance_id is not null", Ct, run));

        // Somebody who validates after a return cannot be added to the returned request: the requester withdraws it and sends the run on a new one.
        Assert.True((await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/return", new { comment = "Once more" }, Ct)).Status);
        var late = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.True((await _h.PostAsync(late, $"{Runs}/{run}/validate", null, Ct)).Json.GetProperty("passed").GetBoolean());
        var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.pay.run.withdraw_returned_first", refused.Json.GetProperty("title").GetString());
        var returned = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.pay_runs where id = $1", Ct, run);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.Rig.Manager, $"/api/wf/instances/{returned}/withdraw", new { reason = "Send it again" }, Ct)).Status);
        var fresh = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct);
        Assert.True(fresh.Status == HttpStatusCode.Accepted, fresh.Body);
        Assert.NotEqual(returned, fresh.Json.GetProperty("instanceId").GetGuid());
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(late, $"/api/wf/tasks/{await PendingTaskAsync(run, late)}/approve", new { comment = "mine" }, Ct)).Status);

        // BR-10: a result that turned negative is never approved (the decision is refused and the run stays in review). Since S1.38b the fingerprint of the
        // review covers each result's amounts (review S1.38b finding 5), so a net changed after the review is refused as a change before the negative-net check.
        await _h.ExecAsync("update hrm.pay_results set net = -1 where pay_run_id = $1 and employment_id = $2", Ct, run, employee);
        var negative = await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/approve", new { comment = "agreed" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, negative.Status);
        Assert.Equal("errors.hrm.pay.run.changed_since_review", negative.Json.GetProperty("title").GetString());
        Assert.Equal("in_review", await RunStatusAsync(run));
        Assert.Equal(["in_review", "review_returned", "in_review", "review_rejected", "in_review", "review_returned", "review_withdrawn", "in_review"],
            (await StagesAsync(run)).Where(x => x.StartsWith("review", StringComparison.Ordinal) || x == "in_review").ToList());
    }

    // ------------------------------------------------------------------ review findings (S1.38a review 1 to 3)

    [Fact]
    public async Task FR_HRM_PAY_13_FR_XM_32_a_change_of_the_pay_group_approval_threshold_waits_for_a_second_person()
    {
        var s = await StageAsync();
        await s.Rig.SettingAsync("hrm.pay.change_approval", true); // the rig switches it off for its set-up; the product default is on
        await _h.ExecAsync("update hrm.pay_groups set approval_threshold = 1000 where id = $1", Ct, s.Rig.Group);
        var preparer = await _h.UserAsync(Ct, null, "payroll_manager");
        var checker = await _h.UserAsync(Ct, null, "payroll_manager");
        var version = await _h.ScalarAsync<long>("select row_version from hrm.pay_groups where id = $1", Ct, s.Rig.Group);
        var asked = await _h.PutAsync(preparer, $"/api/hrm/pay-groups/{s.Rig.Group}", new { rowVersion = version, approvalThreshold = 50_000_000m }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var request = asked.Json.GetProperty("approvalThresholdChange").GetProperty("requestId").GetGuid();
        Assert.Equal(1000m, await _h.ScalarAsync<decimal>("select approval_threshold from hrm.pay_groups where id = $1", Ct, s.Rig.Group)); // nothing changed yet

        // The person who asked never approves it; a second payroll manager does, and only then does the threshold change.
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(preparer, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        Assert.Equal(1000m, await _h.ScalarAsync<decimal>("select approval_threshold from hrm.pay_groups where id = $1", Ct, s.Rig.Group));
        var approved = await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "Budget agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(50_000_000m, await _h.ScalarAsync<decimal>("select approval_threshold from hrm.pay_groups where id = $1", Ct, s.Rig.Group));
    }

    [Fact]
    public async Task FR_HRM_PAY_12_GHR_06_the_variance_report_shows_only_the_rows_whose_salary_class_the_caller_may_read()
    {
        var s = await StageAsync();
        var own = await EmployeeAsync(s, 50_000m);
        await EmployeeAsync(s, 60_000m);
        await EmployeeAsync(s, 70_000m);
        await BaselineAsync(s);
        var run = await CalculatedAsync(s);

        // An employee (own results with the salary class, baseline role) who also reads runs and results of the company without the salary class.
        var viewer = await _h.UserAsync(Ct, null, "employee");
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, ["hrm.pay_runs.read", "hrm.pay.results.read", "hrm.pay_results.read"], [("*", "all")]), null, s.Rig.Today.AddDays(-1), null, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, own, viewer);
        var report = await _h.GetAsync(viewer, $"{Runs}/{run}/variance", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        var rows = report.Json.GetProperty("employees").EnumerateArray().ToList();
        Assert.Equal(own, Assert.Single(rows).GetProperty("employmentId").GetGuid());
        Assert.Equal(rows[0].GetProperty("net").GetDecimal(), report.Json.GetProperty("totals").GetProperty("net").GetDecimal());
        Assert.Equal(1, report.Json.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task FR_XM_26_FR_XM_32_attendance_is_not_reopened_under_a_run_in_review_and_a_cancelled_run_lets_go_of_its_employees()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_000m);
        await EmployeeAsync(s, 55_000m);
        var run = await ValidatedAsync(s);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { }, Ct)).Status);

        var hr = await _h.UserAsync(Ct, null, "payroll_manager");
        var refused = await _h.PostAsync(hr, $"/api/hrm/attendance/periods/{s.Rig.Period.Id}/reopen-request", new { reason = "A week of attendance is missing" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Equal("errors.hrm.attendance.lock.run_in_approval", refused.Json.GetProperty("title").GetString());

        // Rejected (back to calculated), the reopen goes ahead: the run is cancelled and every employee's copy of its status says so.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await PendingTaskAsync(run, approver)}/reject", new { comment = "Attendance first" }, Ct)).Status);
        var second = await _h.UserAsync(Ct, null, "payroll_manager");
        var asked = await _h.PostAsync(hr, $"/api/hrm/attendance/periods/{s.Rig.Period.Id}/reopen-request", new { reason = "A week of attendance is missing" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var task = await _h.ScalarAsync<Guid>("""
            select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' and (assignee_user_id = $2 or assignee_user_id is null) order by created_at desc limit 1
            """, Ct, asked.Json.GetProperty("instanceId").GetGuid(), second);
        var reopened = await _h.PostAsync(second, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(reopened.Status == HttpStatusCode.OK, reopened.Body);
        Assert.Equal("cancelled", await RunStatusAsync(run));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_run_employees where pay_run_id = $1 and run_status <> 'cancelled'", Ct, run));
    }

    // ------------------------------------------------------------------ R-534 (baseline masking): what the payroll approver reads

    [Fact]
    public async Task R534_M2_the_payroll_approver_reviews_and_approves_a_run_without_reading_a_personal_value_and_still_opens_the_trace()
    {
        var s = await StageAsync();
        var employment = await EmployeeAsync(s, 50_000m);
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
        const string Birth = "1979-11-23";
        const string Faith = "test_faith_r534";
        await _h.ExecAsync("update hrm.persons set date_of_birth = $1, religion = $2 where id = $3", Ct, new DateOnly(1979, 11, 23), Faith, person);
        var run = await ValidatedAsync(s);
        var approver = await _h.UserAsync(Ct, null, "payroll_approver");
        var review = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/review", new { comment = "R-534" }, Ct);
        Assert.True(review.Status == HttpStatusCode.Accepted, review.Body);
        var task = await PendingTaskAsync(run, approver);
        var result = await _h.ScalarAsync<Guid>("select id from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

        // The task, the review document, the variance, the results and the trace open for the approver and carry no date of birth or religion. The trace is a restricted
        // field (R-614, R-2282) that the role names, as the approver's work needs.
        foreach (var route in new[] { $"/api/wf/tasks/{task}", $"{Runs}/{run}/review", $"{Runs}/{run}/variance", $"{Runs}/{run}/results", $"/api/hrm/pay-results/{result}/trace" })
        {
            var answer = await _h.GetAsync(approver, route, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{route}: {answer.Body}");
            Assert.DoesNotContain(Birth, answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(Faith, answer.Body, StringComparison.Ordinal);
        }

        Assert.Contains("resultHash", (await _h.GetAsync(approver, $"/api/hrm/pay-results/{result}/trace", Ct)).Body, StringComparison.Ordinal);
        var record = await _h.GetAsync(approver, $"/api/hrm/persons/{person}", Ct);
        Assert.True(record.Status == HttpStatusCode.OK, record.Body);
        Assert.False(record.Json.TryGetProperty("dateOfBirth", out _), record.Body);

        // R-2282 (S1.84a): the auditor's role names the trace too; a role with the same rights that hides restricted fields and does not name it gets neither the trace nor the tax explanation.
        string[] rights = ["hrm.pay.trace.read", "hrm.pay_results.read"];
        (string, string, string)[] hides = [("*", "class:salary", "read_only"), ("*", "class:restricted", "hidden")];
        foreach (var (user, expected) in new[]
                 {
                     (await _h.UserAsync(Ct, null, "auditor"), HttpStatusCode.OK), (await ReaderAsync(rights, hides), HttpStatusCode.Forbidden),
                     (await ReaderAsync(rights, [.. hides, ("hrm.pay.trace", "trace", "read_only")]), HttpStatusCode.OK),
                 })
        {
            Assert.Equal(expected, (await _h.GetAsync(user, $"/api/hrm/pay-results/{result}/trace", Ct)).Status);
            Assert.Equal(expected, (await _h.GetAsync(user, $"/api/hrm/pay-results/{result}/tax-explanation", Ct)).Status);
        }

        // The role console lists the field, so an administrator can see and set it.
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var preview = await _h.GetAsync(admin, $"/api/iam/roles/{await _h.RoleIdAsync("payroll_approver", Ct)}/field-preview?resource=hrm.pay.trace", Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal("read_only", preview.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("field").GetString() == "trace").GetProperty("access").GetString());

        var approved = await _h.PostAsync(approver, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("approved", await RunStatusAsync(run));
    }

    // ------------------------------------------------------------------ a month locked without the employee (S1.87, R-2421, R-2547)

    [Fact]
    public async Task S187_FR_HRM_PAY_11_a_regular_run_names_who_was_not_paid_for_a_locked_month_and_which_one_until_somebody_accepts_it()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_000m); // paid every month
        var (first, month) = await PeriodAsync(s, 2);
        var (second, _) = await PeriodAsync(s, 1);
        var locked = await CalculatedAsync(s, first);
        await LockAsync(locked, 40);

        // Hired after the lock into the locked month; one with the salary from the next month only; one who joined later.
        var late = await EmployeeAsync(s, 40_000m, joining: month.AddDays(9));
        var unsalaried = await s.Rig.HireAsync(month.AddDays(9));
        await s.Rig.PayAsync(unsalaried, s.Structure, month.AddMonths(1), (s.Basic.Id, 30_000m));
        await AccountAsync(s, unsalaried, NewIban(), from: month.AddDays(9));
        var later = await EmployeeAsync(s, 30_000m, joining: month.AddMonths(1));

        var named = $"{PayRunRig.Iso(month)}/{PayRunRig.Iso(month.AddMonths(1).AddDays(-1))}";
        var next = await CalculatedAsync(s, second);
        Assert.Equal([(late, named)], await NamedAsync(s, next));
        Assert.DoesNotContain(later, (await FlagsAsync(s, next)).Where(f => f.Value.Contains("locked_month_unpaid")).Select(f => f.Key));

        // Accepted with a reason, and that run locked: the months after it do not ask again. A month locked again since does.
        var accepted = await ResolveAsync(await _h.UserAsync(Ct, null, "payroll_manager"), next, "accept", [late], PayFlags.LockedMonthUnpaid, "Paid with a one-time input");
        Assert.True(accepted.Status == HttpStatusCode.OK, accepted.Body);
        await LockAsync(next, 20);
        var last = await CalculatedAsync(s);
        Assert.Empty(await NamedAsync(s, last));
        await LockAsync(locked, 10);
        Assert.Equal([(late, named)], await NamedAsync(s, last));

        // A run that is not a month's payroll asks nothing.
        await _h.ExecAsync("update hrm.pay_runs set kind = 'bonus' where id = $1", Ct, last);
        await _h.ExecAsync("update hrm.pay_run_employees set run_kind = 'bonus' where pay_run_id = $1", Ct, last);
        Assert.Empty(await NamedAsync(s, last));
    }

    [Fact]
    public async Task S187_FR_HRM_PAY_11_an_acceptance_covers_only_the_months_it_was_given_for()
    {
        var s = await StageAsync();
        await EmployeeAsync(s, 50_000m);
        var (first, one) = await PeriodAsync(s, 3);
        var (second, two) = await PeriodAsync(s, 2);
        var (third, _) = await PeriodAsync(s, 1);
        await LockAsync(await CalculatedAsync(s, first), 60);
        var middle = await CalculatedAsync(s, second);
        await LockAsync(middle, 50);
        string Named(DateOnly start) => $"{PayRunRig.Iso(start)}/{PayRunRig.Iso(start.AddMonths(1).AddDays(-1))}";
        Task GroupFromAsync(Guid e, DateOnly day) => _h.ExecAsync("update hrm.employment_assignments set valid_from = $2 where employment_id = $1", Ct, e, day);

        // Joined in the first month, by mistake in the pay group from the second month only: that one is named, accepted and settled by the lock.
        var late = await EmployeeAsync(s, 40_000m, joining: one.AddDays(9));
        await GroupFromAsync(late, two);
        var accepting = await _h.UserAsync(Ct, null, "payroll_manager");
        var next = await CalculatedAsync(s, third);
        Assert.Equal([(late, Named(two))], await NamedAsync(s, next));
        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(accepting, next, "accept", [late], PayFlags.LockedMonthUnpaid, "Paid with a one-time input")).Status);
        await LockAsync(next, 40);

        // The mistake is corrected: the first month was never paid, never shown and never accepted, so the next run names it, and only it.
        await GroupFromAsync(late, one.AddDays(9));
        var last = await CalculatedAsync(s);
        Task<bool> AcceptedAsync() => _h.ScalarAsync<bool>("select $3 = any(validation_flags) from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, last, late, PayFlags.AcceptedPrefix + PayFlags.LockedMonthUnpaid);
        Assert.Equal([(late, Named(one))], await NamedAsync(s, last));
        Assert.Equal(HttpStatusCode.OK, (await ResolveAsync(accepting, last, "accept", [late], PayFlags.LockedMonthUnpaid, "Paid by hand")).Status);
        Assert.Equal([(late, Named(one))], await NamedAsync(s, last)); // validated again: still accepted
        Assert.True(await AcceptedAsync());

        // Another month appears in the same run after the acceptance: the warning is open again, for both.
        await LockAsync(middle, 10);
        Assert.Equal([(late, Named(one) + "," + Named(two))], await NamedAsync(s, last));
        Assert.False(await AcceptedAsync());
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Validates the run again and lists who was not paid for a locked month, with the months.</summary>
    private async Task<List<(Guid Employee, string Months)>> NamedAsync(Stage s, Guid run)
    {
        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body); // a warning: it stops nobody's pay
        var flags = await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/flags?flag=locked_month_unpaid", Ct);
        Assert.True(flags.Status == HttpStatusCode.OK, flags.Body);
        return [.. flags.Json.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("employmentId").GetGuid(),
            string.Join(',', i.GetProperty("lockedMonths").EnumerateArray().Select(m => m.GetProperty("start").GetString() + "/" + m.GetProperty("end").GetString()))))];
    }

    /// <summary>The group's period so many months before the rig's.</summary>
    private async Task<(Guid Id, DateOnly Start)> PeriodAsync(Stage s, int monthsBack)
    {
        var start = s.Rig.Period.Start.AddMonths(-monthsBack);
        var taxYear = start.Month >= 7 ? start.Year : start.Year - 1;
        if (await _h.ScalarAsync<long>("select count(*) from hrm.pay_periods where pay_group_id = $1 and tax_year = $2", Ct, s.Rig.Group, taxYear) == 0)
        {
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(s.Rig.Manager, $"/api/hrm/pay-groups/{s.Rig.Group}/periods/generate", new { taxYear }, Ct)).Status);
        }

        return (await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, s.Rig.Group, start), start);
    }

    /// <summary>Marks a run locked so many minutes ago, as the lock leaves it (the newest entry of the stage log counts).</summary>
    private async Task LockAsync(Guid run, int minutesAgo)
    {
        await _h.ExecAsync("""
            update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now() - make_interval(mins => $2))) where id = $1
            """, Ct, run, minutesAgo);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
    }

    private async Task<Guid> ReaderAsync(string[] rights, (string, string, string)[] rules)
    {
        var user = await _h.UserAsync(Ct);
        await _h.AssignAsync(user, await _h.RoleAsync(Ct, rights, [("*", "all")], rules), null, _h.Today.AddDays(-1), null, Ct);
        return user;
    }

    private sealed record Stage(PayRunRig Rig, (Guid Id, string Code) Basic, (Guid Id, string Code) Deduction, (Guid Id, string Code) Bonus, Guid Structure);

    /// <summary>A company of its own with a fixed basic (calendar-day pro-rata), a fixed deduction of 1,000 and a one-time bonus; account changes need nobody else.</summary>
    private async Task<Stage> StageAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx, lanes: 1);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed", "calendar_days"));
        var deduction = await rig.ComponentAsync("deduction", 2, PayRunRig.Version(from, "fixed"));
        var bonus = await rig.ComponentAsync("earning", 3, PayRunRig.Version(from, "manual"), oneTime: true);
        var structure = await rig.StructureAsync(rig.Period.Start.AddDays(-120), (basic.Id, 1, null, null), (deduction.Id, 2, 1_000m, null), (bonus.Id, 3, null, null));
        return new Stage(rig, basic, deduction, bonus, structure);
    }

    /// <summary>An employee of the group with the basic salary, a bank account (its IBAN shared when given) and an NTN unless told otherwise.</summary>
    private async Task<Guid> EmployeeAsync(Stage s, decimal basic, bool bank = true, string? iban = null, bool taxId = true, DateOnly? joining = null, Guid? group = null)
    {
        var start = joining ?? s.Rig.Period.Start.AddDays(-400);
        var employment = await s.Rig.HireAsync(start, group: group);
        await s.Rig.PayAsync(employment, s.Structure, joining ?? s.Rig.Period.Start.AddDays(-120), (s.Basic.Id, basic));
        if (bank)
        {
            await AccountAsync(s, employment, iban ?? NewIban(), from: start);
        }

        if (taxId)
        {
            var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, employment);
            var added = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/persons/{person}/identifiers", new { kind = "ntn", countryCode = "PK", value = Random.Shared.Next(1_000_000, 9_999_999) + "-" + Random.Shared.Next(0, 9) }, Ct);
            Assert.True(added.Status == HttpStatusCode.Created, added.Body);
        }

        return employment;
    }

    private async Task AccountAsync(Stage s, Guid employment, string iban, DateOnly? from = null)
    {
        var change = new
        {
            action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Salary account", iban, splitKind = "remainder",
            validFrom = PayRunRig.Iso(from ?? s.Rig.Period.Start.AddDays(-400)),
        };
        var added = await _h.PostAsync(s.Rig.Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
    }

    private async Task InputsAsync(Stage s, params (Guid Employment, decimal Amount)[] items)
    {
        var added = await _h.PostAsync(s.Rig.Manager, "/api/hrm/pay-inputs", new
        {
            items = items.Select(i => new { employmentId = i.Employment, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, amount = i.Amount }).ToArray(),
        }, Ct);
        Assert.True(added.Status == HttpStatusCode.Created, added.Body);
    }

    /// <summary>The run of the period before, calculated and locked by SQL as S1.38b's lock will leave it: the comparison run (ruling Q8).</summary>
    private async Task<Guid> BaselineAsync(Stage s)
    {
        var (period, _) = await PeriodAsync(s, 1);
        var run = await s.Rig.RunAsync(period);
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await s.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
        return run;
    }

    private static async Task<Guid> CalculatedAsync(Stage s, Guid? period = null, Guid? group = null)
    {
        var run = await s.Rig.RunAsync(period, group);
        await s.Rig.AskAsync(run);
        await s.Rig.RunJobsAsync();
        Assert.Equal("calculated", (await s.Rig.SummaryAsync(run)).GetProperty("status").GetString());
        return run;
    }

    private async Task<Guid> ValidatedAsync(Stage s)
    {
        var run = await CalculatedAsync(s);
        var validated = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/validate", null, Ct);
        Assert.True(validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        return run;
    }

    /// <summary>A second run of the same period (an off-cycle bonus run, S1.39) that paid the employee the one-time component, written as the engine writes results.</summary>
    private async Task SecondRunPayingAsync(Guid run, Guid employment, Guid component)
    {
        var other = Guid.CreateVersion7();
        var result = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.pay_runs (id, company_id, run_no, pay_group_id, pay_period_id, kind, currency_code, stage_log, status, created_at, created_by, updated_at, updated_by)
            select $1, company_id, run_no || '-B', pay_group_id, pay_period_id, 'bonus', currency_code, '[]'::jsonb, 'calculated', now(), created_by, now(), created_by from hrm.pay_runs where id = $2
            """, Ct, other, run);
        await _h.ExecAsync("""
            insert into hrm.pay_results (id, company_id, pay_run_id, employment_id, tax_year, pay_period_id, gross, deductions, net, employer_cost, taxable_income_ytd, tax_ytd,
                worked_days, paid_days, created_at, created_by, updated_at, updated_by)
            select $1, r.company_id, r.id, $2, p.tax_year, p.id, 1000, 0, 1000, 0, 0, 0, 0, 0, now(), r.created_by, now(), r.created_by
            from hrm.pay_runs r join hrm.pay_periods p on p.id = r.pay_period_id where r.id = $3
            """, Ct, result, employment, other);
        await _h.ExecAsync("""
            insert into hrm.pay_result_lines (id, company_id, result_id, pay_period_id, employment_id, component_id, amount, cost_allocation, created_at, created_by, updated_at, updated_by)
            select $1, company_id, id, pay_period_id, employment_id, $2, 1000, '{}'::jsonb, now(), created_by, now(), created_by from hrm.pay_results where id = $3
            """, Ct, Guid.CreateVersion7(), component, result);
    }

    private Task<Answer> ResolveAsync(Guid user, Guid run, string action, Guid[] employments, string? flag, string? reason) =>
        _h.PostAsync(user, $"{Runs}/{run}/flags/resolve", new { action, employmentIds = employments, flag, reason }, Ct);

    /// <summary>The flags of the run's flagged employees as the flags list shows them (raised, or the stored value with <paramref name="raw"/>).</summary>
    private async Task<Dictionary<Guid, List<string>>> FlagsAsync(Stage s, Guid run, bool raw = false)
    {
        var answer = await _h.GetAsync(s.Rig.Manager, $"{Runs}/{run}/flags", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        var map = new Dictionary<Guid, List<string>>();
        foreach (var item in answer.Json.GetProperty("items").EnumerateArray())
        {
            var id = item.GetProperty("employmentId").GetGuid();
            map[id] = raw && item.GetProperty("excludedAs").ValueKind == JsonValueKind.String
                ? [item.GetProperty("excludedAs").GetString()!]
                : [.. item.GetProperty("flags").EnumerateArray().Select(f => f.GetString()!)];
        }

        return map;
    }

    private async Task<string[]> RawFlagsAsync(Guid run, Guid employment) =>
        await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employment);

    private Task<string> RunStatusAsync(Guid run) => _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run);

    private async Task<List<string>> StagesAsync(Guid run) =>
        [.. (await _h.ScalarAsync<string[]>("select array(select e ->> 'stage' from jsonb_array_elements(stage_log) e) from hrm.pay_runs where id = $1", Ct, run))];

    /// <summary>The run's open task the user holds: assigned to them, or a queue task (every payroll approver of the customer may be offered one, R-305 rule R1).</summary>
    private Task<Guid> PendingTaskAsync(Guid run, Guid user) => _h.ScalarAsync<Guid>("""
        select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
        where i.document_type = 'hrm.pay_run' and i.document_id = $1 and t.status = 'pending' and (t.assignee_user_id = $2 or t.assignee_user_id is null)
        order by t.created_at desc limit 1
        """, Ct, run, user);

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
