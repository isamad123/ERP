using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// Cancelling an off-cycle run made by mistake (slice S1.39b Build item 6): a <c>bonus</c>, <c>advance</c> or <c>correction</c> run (S1.62b: an <c>expense_payment</c> or
/// <c>held_release</c> run too, whose claims and holds then wait for another run; S1.82a: an <c>early_salary</c> run, whose reservations are cancelled) (they lock no attendance) that is not yet
/// in review and not calculating, with nobody held in it. Its results are removed (the change log keeps them), the one-time inputs they used are given back, the inputs
/// reserved for it are cancelled (a bonus batch is made again), and the run keeps its number as cancelled (FR-XM-06: never reused). A final-settlement run follows the
/// regular run's rules (S1.43), or is cancelled with its settlement (G24, R-3860).
/// </summary>
internal sealed class OffCycleRunService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IJobRequests jobs,
    IEnumerable<IPayInputProvider> providers,
    EmploymentApplier applier) : IOffCycleRunService
{
    public const string NotCancellable = "errors.hrm.pay.run.not_cancellable";
    public const string HoldsInRun = "errors.hrm.pay.run.holds_in_run";

    private static readonly string[] Cancellable = ["created", "inputs_imported", "calculated", "validated"];

    public async Task<PeopleResult> CancelAsync(Guid runId, OffCycleReasonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.Required] });
        }

        if (reason.Length > OffCycleReasonRequest.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [SalaryHoldService.ReasonLong] });
        }

        if (!await permissions.HasPermissionAsync(PayRunPermissions.Run, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (probe is null || !await scope.AllowsActionAsync(probe, PayRunAccess.Scope, PayRunPermissions.Run, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (probe.Kind is not (PayRunKinds.Bonus or PayRunKinds.Advance or PayRunKinds.Correction or PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease or PayRunKinds.EarlySalary) || !Cancellable.Contains(probe.Status))
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["kind"] = probe.Kind, ["status"] = probe.Status });
        }

        if (Engine.PayCalculator.LastRequest(probe.StageLog) is { } last
            && (await jobs.StatesAsync(last.JobRunIds, cancellationToken).ConfigureAwait(false)).Any(j => j.Status is "queued" or "running"))
        {
            return PeopleResult.Conflict(Engine.PayRunService.Calculating);
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().FirstAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (!Cancellable.Contains(run.Status) || run.RowVersion != probe.RowVersion)
        {
            return PeopleResult.Conflict(NotCancellable, new Dictionary<string, object?> { ["kind"] = run.Kind, ["status"] = run.Status });
        }

        var rows = await db.Set<PayRunEmployee>().Where(e => e.PayRunId == runId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Any(r => r.HoldId is not null && r.Status == "held"))
        {
            return PeopleResult.Conflict(HoldsInRun);
        }

        await CancelRunAsync(db, providers, applier, run, rows, reason, now, user, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = run.Id, status = run.Status, rowVersion = run.RowVersion });
    }

    /// <summary>
    /// Cancels a run held by the caller, before its review, on the caller's transaction: its results go (the change log keeps them), what it used is given back, and it keeps its number (FR-XM-06). Also used
    /// where a settlement is cancelled with its calculated run (G24, R-3860).
    /// </summary>
    internal static async Task CancelRunAsync(HrmDbContext db, IEnumerable<IPayInputProvider> providers, EmploymentApplier applier, PayRun run, List<PayRunEmployee> rows, string reason, DateTimeOffset now, Guid user, CancellationToken ct)
    {
        await Engine.PayCalculator.RemoveResultsAsync(db, providers, run.Id, [.. rows.Where(r => r.Status != "excluded")], PayFlags.Excluded, now, user, ct).ConfigureAwait(false);
        await PaymentRunSources.ReleaseAsync(db, run, null, now, user, ct).ConfigureAwait(false); // S1.62b: the claims and holds wait for another run
        await EarlySalary.EarlySalaryLedger.CancelAsync(db, run, null, now, user, ct).ConfigureAwait(false); // S1.82a: its people may get another early release of the period
        await Expenses.ExpenseSettlement.RetryLateAsync(db, [.. rows.Select(r => r.EmploymentId)], await applier.TodayAsync(run.CompanyId, now, ct).ConfigureAwait(false), now, user, ct).ConfigureAwait(false);
        foreach (var input in await db.Set<PayInput>().Where(i => i.ForRunId == run.Id && i.Status == "pending").ToListAsync(ct).ConfigureAwait(false))
        {
            input.Status = "cancelled";
            EmploymentApplier.Bump(input, now, user);
        }

        run.Status = "cancelled";
        run.TotalGross = null;
        run.TotalNet = null;
        run.TotalEmployer = null;
        run.EmployeeCount = null;
        run.WorkflowInstanceId = null;
        run.StageLog = Engine.PayCalculator.Stage(run.StageLog, "cancelled", now, user, new Dictionary<string, object?> { ["reason"] = reason });
        EmploymentApplier.Bump(run, now, user);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"update hrm.pay_run_employees set run_status = 'cancelled', updated_at = {now}, updated_by = {user}, row_version = row_version + 1 where pay_run_id = {run.Id}", ct).ConfigureAwait(false);
    }
}
