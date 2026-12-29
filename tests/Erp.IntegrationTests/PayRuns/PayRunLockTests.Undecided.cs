using System.Net;
using Erp.IntegrationTests.Jobs;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// What becomes of a one-time input nobody decides on (re-check of R-3612, CR-231; FR-HRM-PAY-07, -11, -38, FR-KRN-IAM-14): it waits as long as its pay period is open, whatever the general expiry of
/// waiting changes says; when the period is closed it ends and its maker is told; and one that ended all the same keeps the run from the lock until its maker enters it again or takes it back.
/// The ends are made by the real daily job.
/// </summary>
public sealed partial class PayRunLockTests
{
    private const string Pending = "/api/iam/maker-checker-requests/pending";

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    [Trait("Requirement", "FR-HRM-PAY-11")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_11_an_entry_waits_longer_than_a_week_while_its_period_is_open_and_the_run_is_not_locked_without_it()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var (waits, cancels) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        await InputsAsync(s, (cancels, 900m));
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where employment_id = $1", Ct, cancels);
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var entry = await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, waits, 5_000m));
        var cancellation = await AskedAsync(officer, $"/api/hrm/pay-inputs/{input}/cancel", null);
        var other = await OtherRequestAsync(officer);
        var admin = await _h.UserAsync(Ct, null, "tenant_admin", "business_user");
        async Task<int> CountAsync() => (await _h.GetAsync(admin, "/api/wf/inbox/counts", Ct)).Json.GetProperty("changeApprovals").GetInt32();
        var before = await CountAsync();
        await OldAsync(entry, cancellation, other);
        Assert.Equal(before - 1, await CountAsync()); // the count on the approvals page leaves out the other kind only

        await ExpireAsync(s);
        Assert.Equal(("pending", "pending", "expired"), (await RequestAsync(entry), await RequestAsync(cancellation), await RequestAsync(other)));
        Assert.Equal(0, await ToldAsync(officer));

        // The payroll manager still finds both, with no last day to decide; the officer sees that they wait.
        var list = (await _h.GetAsync(manager, Pending, Ct)).Json.GetProperty("toDecide").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetGuid());
        Assert.All([entry, cancellation], id => Assert.Equal(System.Text.Json.JsonValueKind.Null, list[id].GetProperty("expiresAt").ValueKind));
        var page = await WaitingOfAsync(officer, s);
        Assert.Equal((2, 2, 0), (page.GetProperty("requests").GetInt32(), page.GetProperty("mine").GetInt32(), page.GetProperty("ended").GetInt32()));

        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);
        Assert.Equal((true, true), (await UndecidedFlagAsync(run, waits), await UndecidedFlagAsync(run, cancels)));
        await NotLockedAsync(s, run, 2);

        // And it can be decided: the approval first ends what is too old, as before every decision.
        await DecidedAsync(manager, entry, "approve");
        Assert.Equal(5_000m, await _h.ScalarAsync<decimal>("select amount from hrm.pay_inputs where employment_id = $1", Ct, waits));
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_38_when_the_period_is_closed_an_undecided_request_ends_and_its_maker_is_told()
    {
        var s = await StageAsync();
        var (waits, cancels) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        await InputsAsync(s, (cancels, 900m));
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where employment_id = $1", Ct, cancels);
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var second = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var entry = await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, waits, 5_000m));
        var cancellation = await AskedAsync(second, $"/api/hrm/pay-inputs/{input}/cancel", null);
        var recent = await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, waits, 70m));
        await OldAsync(entry, cancellation);
        await _h.ExecAsync("update hrm.pay_periods set status = 'closed' where id = $1", Ct, s.Rig.Period.Id);

        await ExpireAsync(s);
        Assert.Equal(("expired", "expired", "pending"), (await RequestAsync(entry), await RequestAsync(cancellation), await RequestAsync(recent)));
        Assert.Equal((1, 1, 0), (await ToldAsync(officer), await ToldAsync(second), await ToldAsync(manager)));
        var text = await _h.ScalarAsync<string>("select title || ' ' || body from ntf.in_app_items where user_id = $1 and event_code = 'hrm.pay.inputs_undecided'", Ct, officer);
        Assert.DoesNotContain("5000", text.Replace(",", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain(await _h.ScalarAsync<string>("select employee_no from hrm.employments where id = $1", Ct, waits), text, StringComparison.Ordinal);

        // The page says it to its maker until they take it back; for payroll nothing of a closed period is left to decide but what still waits.
        var page = await WaitingOfAsync(officer, s);
        Assert.Equal((1, 2), (page.GetProperty("requests").GetInt32(), page.GetProperty("ended").GetInt32()));
        Assert.Equal(1, await ReadinessCountAsync(manager, s));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(second, $"/api/hrm/pay-inputs/waiting/{entry}/take-back", null, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(officer, $"/api/hrm/pay-inputs/waiting/{entry}/take-back", null, Ct)).Status);
        Assert.Equal("withdrawn", await RequestAsync(entry));
        await ExpireAsync(s); // told once
        Assert.Equal((1, 1), (await ToldAsync(officer), await ToldAsync(second)));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-11")]
    [Trait("Requirement", "FR-HRM-PAY-38")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_11_PAY_38_what_ended_undecided_keeps_the_run_from_the_lock_until_its_maker_enters_it_again_or_takes_it_back()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var (again, back, direct, cancels) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 51_000m), await EmployeeAsync(s, 52_000m), await EmployeeAsync(s, 53_000m));
        await InputsAsync(s, (cancels, 900m));
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where employment_id = $1", Ct, cancels);
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var colleague = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Guid[] ended =
        [
            // Twice the same amount for the same person is two payments: entering one again answers for one of them.
            await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, again, 100m, 100m)),
            await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, back, 200m)),
            await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, direct, 300m)),
            await AskedAsync(officer, $"/api/hrm/pay-inputs/{input}/cancel", null),
        ];
        await EndedAsync(ended);

        Assert.Equal(5, await ReadinessCountAsync(manager, s));
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);
        foreach (var employment in new[] { again, back, direct, cancels })
        {
            Assert.True(await UndecidedFlagAsync(run, employment));
        }

        await NotLockedAsync(s, run, 4);

        // Somebody else's entry is not the maker's; taking back is the maker's own.
        await DecidedAsync(manager, await AskedAsync(colleague, "/api/hrm/pay-inputs", Bonus(s, back, 1m)), "reject");
        await NotLockedAsync(s, run, 4);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(officer, $"/api/hrm/pay-inputs/waiting/{ended[1]}/take-back", null, Ct)).Status);
        await NotLockedAsync(s, run, 3);

        // Entered again: it waits like any other, and once decided the earlier one is answered; one line answers for one.
        await DecidedAsync(manager, await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, again, 90m)), "reject");
        await NotLockedAsync(s, run, 3);
        Assert.Equal(1, (await WaitingOfAsync(officer, s)).GetProperty("own").EnumerateArray().Single(o => o.GetProperty("requestId").GetGuid() == ended[0]).GetProperty("lines").GetInt32());
        await DecidedAsync(manager, await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, again, 90m)), "reject");
        await NotLockedAsync(s, run, 2);

        // The cancellation is asked again (once: a second time it is already waiting), refused, and the input stands: the run must take it.
        var repeated = await AskedAsync(officer, $"/api/hrm/pay-inputs/{input}/cancel", null);
        Assert.Equal("errors.hrm.pay.input.cancel_waiting", (await _h.PostAsync(officer, $"/api/hrm/pay-inputs/{input}/cancel", null, Ct)).Json.GetProperty("title").GetString());
        await DecidedAsync(manager, repeated, "reject");
        await NotLockedAsync(s, run, 1);

        // Where the approval is switched off meanwhile, the entry made again is in force at once.
        await s.Rig.SettingAsync("hrm.pay.change_approval", false);
        var entered = await _h.PostAsync(officer, "/api/hrm/pay-inputs", Bonus(s, direct, 300m), Ct);
        Assert.True(entered.Status == HttpStatusCode.Created, entered.Body);
        Assert.Equal(0, (await WaitingOfAsync(officer, s)).GetProperty("ended").GetInt32());
        Assert.Equal("errors.hrm.pay.run.inputs_since_calculation", (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Json.GetProperty("title").GetString());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-09")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_09_the_lock_asks_about_somebody_whose_salary_is_on_hold_too()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var (held, other) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m));
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        var run = await CalculatedAsync(s);
        var hold = await _h.PostAsync(manager, $"{Runs}/{run}/holds", new { employmentId = held, reason = "Clearance first" }, Ct);
        Assert.True(hold.Status == HttpStatusCode.Created, hold.Body);
        await ApprovedAsync(s, run);
        var entry = await AskedAsync(officer, "/api/hrm/pay-inputs", Bonus(s, held, 750m));
        await NotLockedAsync(s, run, 1);

        // Approved after the calculation: the run goes back to take it, held or not, because the held result is paid as it was locked.
        await DecidedAsync(manager, entry, "approve");
        Assert.Equal("errors.hrm.pay.run.inputs_since_calculation", (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal("calculated", await RunStatusAsync(run));
        Assert.NotEqual(Guid.Empty, other);
    }

    // ------------------------------------------------------------------ helpers

    private static object Bonus(Stage s, Guid employment, params decimal[] amounts) =>
        new { items = amounts.Select(a => new { employmentId = employment, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, amount = a }).ToArray() };

    private async Task<Guid> AskedAsync(Guid user, string path, object? body)
    {
        var answer = await _h.PostAsync(user, path, body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Accepted, answer.Body);
        return Assert.Single(answer.Json.GetProperty("requestIds").EnumerateArray()).GetGuid();
    }

    private async Task DecidedAsync(Guid manager, Guid request, string decision)
    {
        var answer = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "looked at" }, Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
    }

    /// <summary>A waiting change of another kind, which ends by age as it always did.</summary>
    private async Task<Guid> OtherRequestAsync(Guid requester)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, created_at, created_by, updated_at, updated_by)
            values ($1, 'role.permissions', 'iam.roles', $2, '{}', $3, 'pending', $4, $3, $4, $3)
            """, Ct, id, Guid.CreateVersion7(), requester, _h.Clock.UtcNow);
        return id;
    }

    /// <summary>The requests were made eight days ago: a day more than <c>iam.maker_checker.expiry_days</c>.</summary>
    private Task OldAsync(params Guid[] requests) =>
        _h.ExecAsync("update iam.maker_checker_requests set created_at = $2, updated_at = $2 where id = any($1)", Ct, requests, _h.Clock.UtcNow.AddDays(-8));

    /// <summary>The requests ended while their period is open: as the daily job never does, and as rows of whatever other origin may stand.</summary>
    private Task EndedAsync(params Guid[] requests) =>
        _h.ExecAsync("update iam.maker_checker_requests set status = 'expired', created_at = $2, updated_at = $3 where id = any($1)", Ct, requests, _h.Clock.UtcNow.AddDays(-8), _h.Clock.UtcNow.AddMinutes(-1));

    /// <summary>The real daily job in the real worker, then the notices of what it raised.</summary>
    private async Task ExpireAsync(Stage s)
    {
        await using var jobs = await s.Rig.JobsAsync();
        var run = await jobs.QueueAsync(KernelJobs.MakerCheckerExpire, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.True(await jobs.StatusAsync(run, Ct) == "succeeded", await jobs.DumpAsync(Ct));
        await jobs.Provider().GetRequiredService<EventDispatcher>().DrainAsync(_h.Code, Ct);
    }

    private Task<string> RequestAsync(Guid id) => _h.ScalarAsync<string>("select status from iam.maker_checker_requests where id = $1", Ct, id);

    private async Task<int> ToldAsync(Guid user) =>
        (int)await _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = 'hrm.pay.inputs_undecided' and link = '/payroll/inputs'", Ct, user);

    private async Task<System.Text.Json.JsonElement> WaitingOfAsync(Guid user, Stage s)
    {
        var answer = await _h.GetAsync(user, $"/api/hrm/pay-inputs/waiting?payPeriodId={s.Rig.Period.Id}", Ct);
        Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        return answer.Json;
    }

    private async Task<int> ReadinessCountAsync(Guid user, Stage s)
    {
        var list = await _h.GetAsync(user, $"/api/hrm/pay-periods/{s.Rig.Period.Id}/readiness", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        return list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "inputs_decided").GetProperty("count").GetInt32();
    }

    private async Task<bool> UndecidedFlagAsync(Guid run, Guid employment) =>
        (await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employment)).Contains("input_waiting");

    /// <summary>Refused by name, and the run stays approved.</summary>
    private async Task NotLockedAsync(Stage s, Guid run, int employees)
    {
        var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(refused.Status == HttpStatusCode.Conflict, refused.Body);
        Assert.Equal(("errors.hrm.pay.run.inputs_waiting", employees), (refused.Json.GetProperty("title").GetString(), refused.Json.GetProperty("employees").GetInt32()));
        Assert.Equal("approved", await RunStatusAsync(run));
    }
}
