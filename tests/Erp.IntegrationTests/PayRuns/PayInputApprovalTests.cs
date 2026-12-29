using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.PayRuns;

/// <summary>
/// Who enters pay and who approves it (R-3415, CR-231; FR-HRM-PAY-06, -07, -08, FR-XM-32), with the shipped roles alone: the payroll officer enters a salary and a one-time amount, a payroll manager
/// approves, and nobody approves their own entry or an amount of their own pay.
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

        // A one-time amount waits; units are paid at the approved rate and do not.
        object Item(decimal? amount, decimal? units = null, Guid? who = null) => new { items = new[] { new { employmentId = who ?? employment, payPeriodId = rig.Period.Id, componentId = bonus.Id, amount, units } } };
        Task<long> RowsAsync() => _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where pay_period_id = $1", Ct, rig.Period.Id);
        var request = RequestOf(await _h.PostAsync(officer, Inputs, Item(4_321.5m), Ct));
        Assert.Equal(0L, await RowsAsync());
        Assert.DoesNotContain("4321", await _h.ScalarAsync<string>("select payload::text from iam.maker_checker_requests where id = $1", Ct, request), StringComparison.Ordinal); // sealed, as every held amount
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(officer, Inputs, Item(null, 2m), Ct)).Status);
        Assert.Equal(1L, await RowsAsync());
        var waiting = await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct);
        Assert.Equal((1, 1), (waiting.Json.GetProperty("requests").GetInt32(), waiting.Json.GetProperty("mine").GetInt32()));
        Assert.Equal(0, (await _h.GetAsync(manager, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct)).Json.GetProperty("mine").GetInt32());

        // The manager sees whom and how much before deciding, and the look is logged; the officer cannot decide.
        var pending = await _h.GetAsync(manager, "/api/iam/maker-checker-requests/pending", Ct);
        Assert.Contains("4321.5", pending.Body, StringComparison.Ordinal);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.pay_inputs'", Ct, manager) > 0);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(officer, request)).Status);
        var done = await DecideAsync(manager, request);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        Assert.Equal(officer, await _h.ScalarAsync<Guid>("select created_by from hrm.pay_inputs where pay_period_id = $1 and amount = 4321.5", Ct, rig.Period.Id)); // recorded for who entered it
        Assert.Equal(0, (await _h.GetAsync(officer, $"{Inputs}/waiting?payPeriodId={rig.Period.Id}", Ct)).Json.GetProperty("requests").GetInt32());

        // A manager who enters is maker and approver of nothing: the entry is in force as before, and nobody enters or approves their own pay.
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(manager, Inputs, Item(100m), Ct)).Status);
        var own = await rig.HireAsync(rig.Today.AddDays(-300));
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, manager, own);
        var onManager = RequestOf(await _h.PostAsync(officer, Inputs, Item(9_000m, who: own), Ct));
        var refused = await DecideAsync(manager, onManager);
        Assert.True((int)refused.Status is 400 or 403 or 409, $"{refused.Status} {refused.Body}");
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where employment_id = $1", Ct, own));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(await _h.UserAsync(Ct, null, "payroll_manager"), onManager)).Status);

        // More than an approver can look through at once is refused, and a run locked meanwhile takes the amount no more (FR-XM-05).
        var many = await _h.PostAsync(officer, Inputs, new { items = Enumerable.Range(0, 101).Select(_ => new { employmentId = employment, payPeriodId = rig.Period.Id, componentId = bonus.Id, amount = 1m }).ToArray() }, Ct);
        Assert.Contains("errors.hrm.pay.input.too_many_held", many.Body, StringComparison.Ordinal);
        var late = RequestOf(await _h.PostAsync(officer, Inputs, Item(77m), Ct));
        var run = await rig.RunAsync();
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked' where id = $1", Ct, run);
        var tooLate = await DecideAsync(manager, late);
        Assert.True((int)tooLate.Status is 400 or 409, $"{tooLate.Status} {tooLate.Body}");
        Assert.Contains("errors.hrm.pay.input", tooLate.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.pay_inputs where amount = 77 and pay_period_id = $1", Ct, rig.Period.Id));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(manager, late, "reject")).Status); // it can still be put away
    }
}
