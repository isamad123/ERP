using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// Applies a held reopen of a locked run when a second person approves it (slice S1.38b Build item 7, FR-HRM-PAY-14: elevated permission and maker-checker; FR-XM-32:
/// the kernel refuses the requester). The approver holds <c>hrm.pay.run.reopen</c> and sees the run in their data scope. On approval, in the approval's transaction,
/// the run must still be locked with nothing paid, posted or recovered from loans (ruling Q3); it goes back to <c>calculated</c> with the reason in
/// <c>reopened_reason</c> and the stage log, its approval let go, every employee's copy of its status following. The reopen is a security event of kind
/// <c>override</c> for the FR-XM-32 exception report and publishes <c>hrm.pay_run.reopened</c>. The attendance period stays locked (FR-XM-26): it was locked for this
/// run, and a recalculation finds it locked.
/// </summary>
internal sealed class PayRunReopenHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IAuditEvents audit) : IHeldChangeHandler
{
    public string Kind => PayRunFinalizeService.ReopenKind;

    public string ApprovePermission => PayRunPermissions.Reopen;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.RunId && r.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        return run is not null && await scope.AllowsActionAsync(run, PayRunAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        var reason = change.Reason?.Trim();
        if (Read(change) is not { } plan || string.IsNullOrEmpty(reason))
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {plan.RunId} for update", ct).ConfigureAwait(false);
        }

        var run = await db.Set<PayRun>().FirstOrDefaultAsync(r => r.Id == plan.RunId && r.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (run is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (await PayRunFinalizeService.ReopenRefusalAsync(db, run, ct).ConfigureAwait(false) is { } refused)
        {
            return new HeldChangeProblem(refused.Error!);
        }

        if (!apply)
        {
            return null;
        }

        var now = clock.UtcNow;
        var by = actor.UserId;
        var retro = await db.Set<RetroAdjustment>().CountAsync(a => a.AppliedInRunId == run.Id && a.Status == "applied", ct).ConfigureAwait(false);
        run.Status = "calculated";
        run.ReopenedReason = reason;
        run.WorkflowInstanceId = null;
        run.StageLog = PayCalculator.Stage(run.StageLog, "reopened", now, by, new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["requestId"] = change.RequestId,
            ["requestedBy"] = change.RequestedBy,
            ["retroReleased"] = retro,
        });
        EmploymentApplier.Bump(run, now, by);
        await PayRunStageService.PublishAsync(db, run, PayRunEvents.Reopened, now, by, new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["requested_by"] = change.RequestedBy,
            ["approved_by"] = by,
        }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await PayRunStageService.MirrorAsync(db, run, now, by, ct).ConfigureAwait(false);
        await OffCycle.PaymentRunSources.ReopenedAsync(db, run, now, by, ct).ConfigureAwait(false); // S1.62b: its holds are released again, still reserved for it

        // S1.44b: the fund entries of the run are taken back with reversing entries (the ledger only grows); a withdrawal that already used the money refuses the reopen.
        try
        {
            await Compensation.ProvidentFundPosting.ReverseAsync(db, run.Id, now, by, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { ConstraintName: "ck_provident_fund_ledger_balance" })
        {
            return new HeldChangeProblem("errors.hrm.fund.reopen_withdrawn");
        }
        catch (Compensation.FundRefusedException refusedByFund)
        {
            return new HeldChangeProblem(refusedByFund.ErrorKey);
        }

        // S1.39a (slice S1.39 Build item 2): the retroactive adjustments the run paid are let go, now that it is no longer locked; the recalculation reads them again.
        await Retro.RetroLocking.ReleaseAsync(db, run.Id, now, by, ct).ConfigureAwait(false);

        // S1.82a (CR-201): what the run took off for early payments is given back to their balances; the recalculation takes it off again.
        var today = await ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(run.CompanyId, now, ct).ConfigureAwait(false); // the company's day (R-2176)
        await EarlySalary.EarlySalaryLedger.ReturnAsync(db, run, null, today, now, by, ct).ConfigureAwait(false);
        await audit.RecordAsync("hrm.pay_run.reopened", PayRunEvents.AggregateType, run.Id, new
        {
            kind = "override",
            permission = PayRunPermissions.Reopen,
            pay_run_id = run.Id,
            run_no = run.RunNo,
            reason,
            requested_by = change.RequestedBy,
            approved_by = by,
            request_id = change.RequestId,
        }, transaction, ct).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.RunId, cancellationToken).ConfigureAwait(false);
        if (run is null)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = run.RunNo, ["ur"] = run.RunNo };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.run.detail.status", "text", Text: run.Status),
            new HeldChangeDetail("hrm.pay.run.detail.reopen_to", "text", Text: "calculated"),
        ]);
    }

    private static PayRunReopenPlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<PayRunReopenPlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
