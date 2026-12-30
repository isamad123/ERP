using System.Net;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// One-time inputs and cancellations nobody has decided (R-3612, CR-231; FR-HRM-PAY-07, -10, -11, -38): validation warns, the readiness list names them, a calculation leaves an input alone whose
/// cancellation waits, and the run is not locked over them.
/// </summary>
public sealed partial class PayRunLockTests
{
    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-11")]
    [Trait("Requirement", "FR-HRM-PAY-38")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_11_PAY_38_what_waits_for_a_payroll_manager_is_named_by_validation_and_readiness_and_keeps_the_run_from_the_lock()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var (waits, cancels, other) = (await EmployeeAsync(s, 50_000m), await EmployeeAsync(s, 60_000m), await EmployeeAsync(s, 70_000m));
        await InputsAsync(s, (cancels, 900m));
        var input = await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where employment_id = $1", Ct, cancels);
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        async Task<Guid> AskAsync(string path, object? body)
        {
            var answer = await _h.PostAsync(officer, path, body, Ct);
            Assert.True(answer.Status == HttpStatusCode.Accepted, answer.Body);
            return Assert.Single(answer.Json.GetProperty("requestIds").EnumerateArray()).GetGuid();
        }

        async Task DecideAsync(Guid request, string decision)
        {
            var answer = await _h.PostAsync(manager, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "looked at" }, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
        }

        async Task<(string Status, int Count, string Body)> ReadyAsync()
        {
            var list = await _h.GetAsync(manager, $"/api/hrm/pay-periods/{s.Rig.Period.Id}/readiness", Ct);
            var item = list.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "inputs_decided");
            return (item.GetProperty("status").GetString()!, item.GetProperty("count").GetInt32(), item.ToString());
        }

        Assert.Equal("passed", (await ReadyAsync()).Status);
        var entry = await AskAsync("/api/hrm/pay-inputs", new { items = new[] { new { employmentId = waits, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, units = 2m } } });
        var cancellation = await AskAsync($"/api/hrm/pay-inputs/{input}/cancel", null);
        var ready = await ReadyAsync();
        Assert.True(ready is ("failed", 2, _), ready.Body);
        Assert.Contains(waits.ToString(), ready.Body, StringComparison.Ordinal);
        Assert.Contains(cancels.ToString(), ready.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(other.ToString(), ready.Body, StringComparison.Ordinal);

        // The calculation leaves the input alone while its cancellation waits, so either decision can still be carried out. Validation warns of both people and of nobody else.
        var run = await CalculatedAsync(s);
        Assert.Equal("pending", await _h.ScalarAsync<string>("select status from hrm.pay_inputs where id = $1", Ct, input));
        await ApprovedAsync(s, run);
        async Task<bool> WarnedAsync(Guid employment) => (await _h.ScalarAsync<string[]>("select validation_flags from hrm.pay_run_employees where pay_run_id = $1 and employment_id = $2", Ct, run, employment)).Contains("input_waiting");
        Assert.Equal((true, true, false), (await WarnedAsync(waits), await WarnedAsync(cancels), await WarnedAsync(other)));

        // Not locked, not sent back: it stays approved, and the answer says how many people are concerned and who.
        async Task WaitsForAsync(int employees)
        {
            var refused = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.Status);
            Assert.Equal("errors.hrm.pay.run.inputs_waiting", refused.Json.GetProperty("title").GetString());
            Assert.Equal((employees, employees), (refused.Json.GetProperty("employees").GetInt32(), refused.Json.GetProperty("employeeNumbers").GetArrayLength()));
            Assert.Equal("approved", await RunStatusAsync(run));
        }

        await WaitsForAsync(2);
        await DecideAsync(entry, "reject");
        await WaitsForAsync(1);
        await DecideAsync(cancellation, "approve");
        Assert.Equal("passed", (await ReadyAsync()).Status);
        var locked = await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        Assert.Equal(60_000m, await _h.ScalarAsync<decimal>("select gross from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, cancels)); // without the cancelled 900
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-10")]
    public async Task R_3612_FR_HRM_PAY_07_PAY_10_an_entry_approved_after_the_calculation_sends_the_run_back_so_it_is_paid()
    {
        var s = await StageAsync();
        await GoLiveAsync(s);
        var employment = await EmployeeAsync(s, 50_000m);
        await s.Rig.SettingAsync("hrm.pay.change_approval", true);
        var run = await CalculatedAsync(s);
        await ApprovedAsync(s, run);
        var asked = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_officer"), "/api/hrm/pay-inputs", new { items = new[] { new { employmentId = employment, payPeriodId = s.Rig.Period.Id, componentId = s.Bonus.Id, amount = 750m } } }, Ct);
        Assert.Equal("errors.hrm.pay.run.inputs_waiting", (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Json.GetProperty("title").GetString());
        var approved = await _h.PostAsync(await _h.UserAsync(Ct, null, "payroll_manager"), $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestIds")[0].GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("errors.hrm.pay.run.inputs_since_calculation", (await _h.PostAsync(s.Rig.Manager, $"{Runs}/{run}/lock", null, Ct)).Json.GetProperty("title").GetString());
        Assert.Equal("calculated", await RunStatusAsync(run));
    }
}
