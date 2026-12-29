using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Who enters pay and who approves it (R-3415, CR-231; FR-HRM-PAY-06, -07, -08, FR-XM-32), with the shipped roles alone: somebody enters a salary or a one-time input (an amount or units), another
/// payroll manager approves, and nobody approves their own entry or an input of their own pay. An input in force is cancelled by whoever may approve pay, else it waits too.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayInputApprovalTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Inputs = "/api/hrm/pay-inputs";

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Item(PayRunRig rig, Guid component, Guid employment, decimal? amount, decimal? units = null) =>
        new { items = new[] { new { employmentId = employment, payPeriodId = rig.Period.Id, componentId = component, amount, units } } };

    private Task<long> RowsAsync(PayRunRig rig) => _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where pay_period_id = $1", Ct, rig.Period.Id);

    private Task<string> StatusAsync(Guid input) => _h.ScalarAsync<string>("select status from hrm.pay_inputs where id = $1", Ct, input);

    /// <summary>A company with a salary, a one-time component and an employee; the approval on, as shipped (the rig switches it off for its set-up).</summary>
    private async Task<(PayRunRig Rig, Guid Bonus, string Code, Guid Employment, Guid Officer, Guid Manager)> CompanyAsync()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var bonus = await rig.ComponentAsync("earning", 2, PayRunRig.Version(rig.Period.Start.AddDays(-400), "manual"), oneTime: true);
        var employment = await rig.HireAsync(rig.Today.AddDays(-300));
        await rig.SettingAsync("hrm.pay.change_approval", true);
        return (rig, bonus.Id, bonus.Code, employment, await _h.UserAsync(Ct, null, "payroll_officer"), await _h.UserAsync(Ct, null, "payroll_manager"));
    }

    /// <summary>An input in force: entered by the officer and approved by the manager.</summary>
    private async Task<Guid> InForceAsync(PayRunRig rig, Guid bonus, Guid employment, Guid officer, Guid manager, decimal amount)
    {
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(manager, RequestOf(await _h.PostAsync(officer, Inputs, Item(rig, bonus, employment, amount), Ct)))).Status);
        return await _h.ScalarAsync<Guid>("select id from hrm.pay_inputs where pay_period_id = $1 and amount = $2", Ct, rig.Period.Id, amount);
    }

    private Task<Answer> DecideAsync(Guid who, Guid request, string decision = "approve") => _h.PostAsync(who, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "agreed" }, Ct);

    private static Guid RequestOf(Answer answer)
    {
        Assert.True(answer.Status == HttpStatusCode.Accepted, $"{answer.Status} {answer.Body}");
        Assert.Equal("pending", answer.Json.GetProperty("status").GetString());
        return Assert.Single(answer.Json.GetProperty("requestIds").EnumerateArray()).GetGuid();
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-06")]
    [Trait("Requirement", "FR-HRM-PAY-07")]
    [Trait("Requirement", "FR-HRM-PAY-08")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_PAY_06_PAY_07_FR_XM_32_the_officer_enters_and_a_manager_approves_and_nobody_their_own()
    {
        var rig = await PayRunRig.CreateAsync(_h, fx);
        var from = rig.Period.Start.AddDays(-400);
        var basic = await rig.ComponentAsync("earning", 1, PayRunRig.Version(from, "fixed"));
        var bonus = await rig.ComponentAsync("earning", 2, PayRunRig.Version(from, "manual"), oneTime: true);
        var structure = await rig.StructureAsync(from, (basic.Id, 1, null, null));
        var employment = await rig.HireAsync(rig.Today.AddDays(-300));
        await rig.SettingAsync("hrm.pay.change_approval", true); // as shipped; the rig switches it off for its set-up
        var officer = await _h.UserAsync(Ct, null, "payroll_officer");
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");

        // A salary: entered by the officer, in force once a manager approved it.
        var salary = await _h.PostAsync(officer, $"/api/hrm/employments/{employment}/compensation", new { structureId = structure, validFrom = PayRunRig.Iso(rig.Period.Start), reasonCode = "initial_pay", lines = new[] { new { componentId = basic.Id, amount = 80_000m } } }, Ct);
        Assert.True(salary.Status == HttpStatusCode.Accepted, salary.Body);
        var salaryRequest = salary.Json.GetProperty("requestId").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(officer, salaryRequest)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1", Ct, employment));
        var approved = await DecideAsync(manager, salaryRequest);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from hrm.compensation_assignments where employment_id = $1", Ct, employment));

        // A one-time amount waits, and so do units, which are paid at the rate of the salary.
        object Entry(decimal? amount, decimal? units = null, Guid? who = null) => Item(rig, bonus.Id, who ?? employment, amount, units);
        var request = RequestOf(await _h.PostAsync(officer, Inputs, Entry(4_321.5m), Ct));
        var inUnits = RequestOf(await _h.PostAsync(officer, Inputs, Entry(null, 2m), Ct));
        Assert.Equal(0L, await RowsAsync(rig));
        Assert.DoesNotContain("4321", await _h.ScalarAsync<string>("select payload::text from iam.maker_checker_requests where id = $1", Ct, request), StringComparison.Ordinal); // sealed, as every held amount
        var waiting = await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct);
        Assert.Equal((2, 2), (waiting.Json.GetProperty("requests").GetInt32(), waiting.Json.GetProperty("mine").GetInt32()));
        Assert.Equal(new[] { request, inUnits }.Order(), waiting.Json.GetProperty("own").EnumerateArray().Select(o => o.GetProperty("requestId").GetGuid()).Order());
        var others = await _h.GetAsync(manager, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct);
        Assert.Equal((2, 0, 0), (others.Json.GetProperty("requests").GetInt32(), others.Json.GetProperty("mine").GetInt32(), others.Json.GetProperty("own").GetArrayLength()));

        // The manager sees whom and how much before deciding, and the look is logged; the officer cannot decide.
        var pending = await _h.GetAsync(manager, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("4321.5", pending.Body, StringComparison.Ordinal);
        Assert.Contains($"{bonus.Code}: 2 ×", pending.Body.Replace("\\u00D7", "×", StringComparison.OrdinalIgnoreCase), StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_inputs'", Ct, manager) > 0);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(officer, request)).Status);
        var done = await DecideAsync(manager, request);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(officer, await _h.ScalarAsync<Guid>("select created_by from hrm.pay_inputs where pay_period_id = $1 and amount = 4321.5", Ct, rig.Period.Id)); // recorded for who entered it
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(manager, inUnits)).Status);
        Assert.Equal(2m, await _h.ScalarAsync<decimal>("select units from hrm.pay_inputs where pay_period_id = $1 and amount is null", Ct, rig.Period.Id));
        Assert.Equal(0, (await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct)).Json.GetProperty("requests").GetInt32());

        // What a manager enters waits for another one, also when they hold both roles.
        var both = await _h.UserAsync(Ct, null, "payroll_officer", "payroll_manager");
        foreach (var maker in new[] { manager, both })
        {
            var entered = RequestOf(await _h.PostAsync(maker, Inputs, Entry(100m), Ct));
            Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(maker, entered)).Status);
            Assert.Equal(HttpStatusCode.OK, (await DecideAsync(maker == manager ? both : manager, entered)).Status);
        }

        // Nobody enters or approves an input of their own pay.
        var own = await rig.HireAsync(rig.Today.AddDays(-300));
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, manager, own);
        var onManager = RequestOf(await _h.PostAsync(officer, Inputs, Entry(9_000m, who: own), Ct));
        var refused = await DecideAsync(manager, onManager);
        Assert.True((int)refused.Status is 400 or 403 or 409, $"{refused.Status} {refused.Body}");
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where employment_id = $1", Ct, own));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(await _h.UserAsync(Ct, null, "payroll_manager"), onManager)).Status);

        // More than an approver can look through at once is refused, and a run locked meanwhile takes the amount no more (FR-XM-05).
        var many = await _h.PostAsync(officer, Inputs, new { items = Enumerable.Range(0, 101).Select(_ => new { employmentId = employment, payPeriodId = rig.Period.Id, componentId = bonus.Id, amount = 1m }).ToArray() }, Ct);
        Assert.Contains("errors.hrm.pay.input.too_many_held", many.Body, StringComparison.Ordinal);
        var late = RequestOf(await _h.PostAsync(officer, Inputs, Entry(77m), Ct));
        var run = await rig.RunAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        var tooLate = await DecideAsync(manager, late);
        Assert.True((int)tooLate.Status is 400 or 409, $"{tooLate.Status} {tooLate.Body}");
        Assert.Contains("errors.hrm.pay.input", tooLate.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where amount = 77 and pay_period_id = $1", Ct, rig.Period.Id));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(manager, late, "reject")).Status); // it can still be put away
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-07")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task FR_HRM_PAY_07_FR_XM_32_an_input_in_force_is_cancelled_by_whoever_may_approve_pay_else_the_cancellation_waits_and_its_maker_takes_back_what_waits()
    {
        var (rig, bonus, code, employment, officer, manager) = await CompanyAsync();
        var (first, second) = (await InForceAsync(rig, bonus, employment, officer, manager, 610m), await InForceAsync(rig, bonus, employment, officer, manager, 620m));

        // The officer asks, the input stands until a payroll manager approves; asking twice is refused.
        var request = RequestOf(await _h.PostAsync(officer, $"{Inputs}/{first}/cancel", null, Ct));
        Assert.Equal("pending", await StatusAsync(first));
        Assert.Contains("errors.hrm.pay.input.cancel_waiting", (await _h.PostAsync(officer, $"{Inputs}/{first}/cancel", null, Ct)).Body, StringComparison.Ordinal);
        var waiting = (await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct)).Json;
        Assert.Equal(first, Assert.Single(waiting.GetProperty("cancelling").EnumerateArray()).GetGuid());
        Assert.Equal("cancellation", Assert.Single(waiting.GetProperty("own").EnumerateArray()).GetProperty("kind").GetString());
        Assert.Contains($"{code}: 610", (await _h.GetAsync(manager, "/api/iam/maker-checker-requests/pending", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(officer, request)).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(manager, request)).Status);
        Assert.Equal("cancelled", await StatusAsync(first));

        // The right to approve in another company is no right here (R-2288).
        var elsewhere = await _h.UserAsync(Ct, null, "payroll_officer");
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("payroll_manager", Ct), await _h.CompanyAsync(Ct), rig.Today.AddDays(-1), null, Ct);
        var asked = RequestOf(await _h.PostAsync(elsewhere, $"{Inputs}/{second}/cancel", null, Ct));
        Assert.Equal("pending", await StatusAsync(second));

        // Its maker takes a waiting request back, nobody else does, and not twice; then nobody can approve it.
        Task<Answer> BackAsync(Guid who, Guid id) => _h.PostAsync(who, $"{Inputs}/waiting/{id}/take-back", null, Ct);
        var entry = RequestOf(await _h.PostAsync(officer, Inputs, Item(rig, bonus, employment, 630m), Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await BackAsync(manager, entry)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await BackAsync(officer, asked)).Status);
        Assert.Equal(HttpStatusCode.OK, (await BackAsync(officer, entry)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await BackAsync(officer, entry)).Status);
        Assert.Equal(HttpStatusCode.OK, (await BackAsync(elsewhere, asked)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await DecideAsync(manager, entry)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'iam.maker_checker_requests' and entity_id = $1 and action = 'status' and actor_user_id = $2", Ct, entry, officer));
        Assert.Equal(0, (await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct)).Json.GetProperty("requests").GetInt32());

        // Whoever approves pay cancels at once, and with the approval off everybody does and an entry is in force at once.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager, $"{Inputs}/{second}/cancel", null, Ct)).Status);
        Assert.Equal("cancelled", await StatusAsync(second));
        await rig.SettingAsync("hrm.pay.change_approval", false);
        var atOnce = await _h.PostAsync(officer, Inputs, Item(rig, bonus, employment, null, 3m), Ct);
        Assert.True(atOnce.Status == HttpStatusCode.Created, atOnce.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(officer, $"{Inputs}/{atOnce.Json.GetProperty("items")[0].GetProperty("id").GetGuid()}/cancel", null, Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "GHR-06")]
    [Trait("Requirement", "FR-HRM-PAY-07")]
    public async Task R_3614_GHR_06_an_approver_who_may_not_see_the_amounts_reads_none_and_approves_none_and_one_of_another_company_finds_nothing()
    {
        var (rig, bonus, _, employment, officer, manager) = await CompanyAsync();
        var inForce = await InForceAsync(rig, bonus, employment, officer, manager, 7_310.25m);
        var entry = RequestOf(await _h.PostAsync(officer, Inputs, Item(rig, bonus, employment, 7_320.25m), Ct));
        var cancellation = RequestOf(await _h.PostAsync(officer, $"{Inputs}/{inForce}/cancel", null, Ct));
        foreach (var access in new[] { "hidden", "masked" })
        {
            var blind = await _h.UserAsync(Ct);
            await _h.AssignAsync(blind, await _h.RoleAsync(Ct, ["hrm.pay.change.approve", "hrm.pay_inputs.read"], [("*", "all")], [("*", "class:salary", access)]), null, rig.Today.AddDays(-1), null, Ct);
            var list = await _h.GetAsync(blind, "/api/iam/maker-checker-requests/pending", Ct);
            Assert.Contains(entry.ToString(), list.Body, StringComparison.Ordinal); // the request itself is theirs to see
            Assert.Contains("hrm.pay.change.detail.amount_hidden", list.Body, StringComparison.Ordinal);
            Assert.DoesNotMatch("7310|7320", list.Body);
            foreach (var request in new[] { entry, cancellation })
            {
                var refused = await DecideAsync(blind, request);
                Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
                Assert.Contains("errors.hrm.pay.approver_cannot_see_amounts", refused.Body, StringComparison.Ordinal);
            }
        }

        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("payroll_manager", Ct), await _h.CompanyAsync(Ct), rig.Today.AddDays(-1), null, Ct);
        Assert.DoesNotMatch($"{entry}|{cancellation}", (await _h.GetAsync(elsewhere, "/api/iam/maker-checker-requests/pending", Ct)).Body);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(elsewhere, entry)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await DecideAsync(elsewhere, cancellation)).Status);
        Assert.Equal((1L, "pending"), (await RowsAsync(rig), await StatusAsync(inForce)));
    }
}
