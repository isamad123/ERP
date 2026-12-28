using System.Data.Common;
using System.Text.Json;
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
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>The pending adjustments of a pay group, and their deferral from a run or cancellation (slice S1.39b; see <see cref="IRetroAdjustmentService"/>).</summary>
internal sealed class RetroAdjustmentService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IHeldChanges held,
    ISensitiveAccessLog accessLog,
    ICurrentActor actor) : IRetroAdjustmentService
{
    private const string P = "errors.hrm.pay.retro.";

    /// <summary>Review S1.39b finding 6 (FR-XM-32): nobody asks for or approves the deferral or cancellation of their own adjustment.</summary>
    public const string OwnPay = P + "own_pay";
    public const string NotPending = P + "not_pending";
    public const string RunRequired = P + "run_required";
    public const string RunNotOpen = P + "run_not_open";
    public const string Waiting = P + "change_waiting";
    public const string ReasonLong = P + "reason_long";
    public const string Kind = "hrm.retro_adjustment.change";

    /// <summary>The stage-log entry of a run that lists the adjustments deferred from it (ids only).</summary>
    public const string DeferredStage = "retro_deferred";

    public const string Defer = "defer";
    public const string Cancel = "cancel";

    /// <summary>The run statuses an adjustment may be deferred from: before the review (a later calculation leaves it out).</summary>
    private static readonly string[] Open = ["created", "inputs_imported", "calculated", "validated"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid? payGroupId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("hrm.retro_adjustments.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var wanted = string.IsNullOrWhiteSpace(status) ? "pending" : status.Trim();
        var adjustments = await scope.ApplyAsync(db.Set<RetroAdjustment>().AsNoTracking().Where(a => a.Status == wanted), RetroAdjustmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await (from a in adjustments
                          join r in db.Set<PayRun>().AsNoTracking() on a.OriginalRunId equals r.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on a.OriginalPayPeriodId equals p.Id
                          join c in db.Set<PayComponent>().AsNoTracking() on a.ComponentId equals c.Id
                          join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                          where payGroupId == null || r.PayGroupId == payGroupId
                          orderby e.EmployeeNo, p.StartDate, c.Code
                          select new { Adjustment = a, r.RunNo, r.PayGroupId, p.StartDate, p.EndDate, c.Code, e.EmployeeNo,
                              AppliedRunNo = db.Set<PayRun>().Where(x => x.Id == a.AppliedInRunId).Select(x => x.RunNo).FirstOrDefault() })
            .Take(1000).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(RetroAdjustmentAccess.Fields, RetroAdjustmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync([.. rows.Select(r => r.Adjustment)], Source, cancellationToken).ConfigureAwait(false);
        var shown = 0;
        var items = rows.Select((x, i) =>
        {
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = x.Adjustment.Id,
                ["employmentId"] = x.Adjustment.EmploymentId,
                ["employeeNo"] = x.EmployeeNo,
                ["componentId"] = x.Adjustment.ComponentId,
                ["componentCode"] = x.Code,
                ["originalRunId"] = x.Adjustment.OriginalRunId,
                ["originalRunNo"] = x.RunNo,
                ["payGroupId"] = x.PayGroupId,
                ["periodStart"] = x.StartDate,
                ["periodEnd"] = x.EndDate,
                ["causeType"] = x.Adjustment.CauseType,
                ["causeId"] = x.Adjustment.CauseId,
                ["workedOutAt"] = x.Adjustment.CreatedAt, // review S1.39a finding 11: the cause worked out at this time, not necessarily the one that changed the facts
                ["status"] = x.Adjustment.Status,
                ["appliedInRunId"] = x.Adjustment.AppliedInRunId,
                ["appliedInRunNo"] = x.AppliedRunNo,
                ["currencyCode"] = x.Adjustment.CurrencyCode,
            };
            if (access[i].Of("amount") >= FieldAccessLevel.ReadOnly)
            {
                item["amount"] = x.Adjustment.Amount;
                shown++;
            }

            return item;
        }).ToList();
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.retro_adjustments", null, ["amount"], "view", shown, cancellationToken).ConfigureAwait(false); // FR-KRN-AUD-02
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public Task<PeopleResult> DeferAsync(Guid adjustmentId, RetroAdjustmentChange request, CancellationToken cancellationToken) => AskAsync(adjustmentId, Defer, request, cancellationToken);

    public Task<PeopleResult> CancelAsync(Guid adjustmentId, RetroAdjustmentChange request, CancellationToken cancellationToken) => AskAsync(adjustmentId, Cancel, request, cancellationToken);

    private async Task<PeopleResult> AskAsync(Guid adjustmentId, string action, RetroAdjustmentChange request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [PersonService.Required];
        }
        else if (reason.Length > OffCycleReasonRequest.MaxReason)
        {
            errors["reason"] = [ReasonLong];
        }

        if (action == Defer && request.PayRunId is null)
        {
            errors["payRunId"] = [RunRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (!await permissions.HasPermissionAsync(OffCyclePermissions.RetroAdjust, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var adjustment = await db.Set<RetroAdjustment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == adjustmentId, ct).ConfigureAwait(false);
        if (adjustment is null || !await scope.AllowsActionAsync(adjustment, RetroAdjustmentAccess.Scope, OffCyclePermissions.RetroAdjust, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OffCycle.SalaryHoldService.OwnPayAsync(db, adjustment.EmploymentId, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnPay);
        }

        var plan = new RetroChangePlan(adjustment.Id, adjustment.CompanyId, action, action == Defer ? request.PayRunId : null);
        if (await ProblemAsync(db, plan, ct).ConfigureAwait(false) is { } problem)
        {
            return problem == "errors.data.not_found" ? PeopleResult.NotFound : PeopleResult.Conflict(problem);
        }

        if ((await held.PendingAsync(Kind, adjustmentId, ct).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict(Waiting);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(Kind, "hrm.retro_adjustments", adjustment.Id, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), reason), tx.GetDbTransaction(), ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = adjustment.Id, action, requestId });
    }

    internal sealed record RetroChangePlan(Guid AdjustmentId, Guid CompanyId, string Action, Guid? RunId);

    /// <summary>Why the change cannot be made now, or null: the adjustment must be pending; a deferral names an open run of the company that may pay it (not yet in review).</summary>
    internal static async Task<string?> ProblemAsync(HrmDbContext db, RetroChangePlan plan, CancellationToken ct)
    {
        var adjustment = await db.Set<RetroAdjustment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == plan.AdjustmentId && a.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (adjustment is null || plan.Action is not (Defer or Cancel))
        {
            return "errors.data.not_found";
        }

        if (adjustment.Status != "pending")
        {
            return NotPending;
        }

        if (plan.Action == Defer)
        {
            var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.RunId && r.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
            if (run is null || !Open.Contains(run.Status) || run.Kind is not (PayRunKinds.Regular or PayRunKinds.Correction or PayRunKinds.FinalSettlement))
            {
                return RunNotOpen;
            }
        }

        return null;
    }

    /// <summary>Applies an approved change: a deferral is a <c>retro_deferred</c> entry in the run's stage log (the next calculation leaves the adjustment out); a cancellation ends it (pending to cancelled, database rule).</summary>
    internal static async Task<HeldChangeProblem?> ApplyAsync(HrmDbContext db, RetroChangePlan plan, HeldChange change, Guid approver, DateTimeOffset now, bool apply, CancellationToken ct)
    {
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.retro_adjustments where id = {plan.AdjustmentId} for update", ct).ConfigureAwait(false);
            if (plan.RunId is { } locked)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {locked} for update", ct).ConfigureAwait(false);
            }
        }

        if (await ProblemAsync(db, plan, ct).ConfigureAwait(false) is { } problem)
        {
            return new HeldChangeProblem(problem);
        }

        var subject = await db.Set<RetroAdjustment>().AsNoTracking().Where(a => a.Id == plan.AdjustmentId).Select(a => a.EmploymentId).FirstAsync(ct).ConfigureAwait(false);
        if (await OffCycle.SalaryHoldService.OwnPayAsync(db, subject, approver, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(OwnPay, Forbidden: true);
        }

        if (!apply)
        {
            return null;
        }

        if (plan.Action == Cancel)
        {
            var adjustment = await db.Set<RetroAdjustment>().FirstAsync(a => a.Id == plan.AdjustmentId, ct).ConfigureAwait(false);
            adjustment.Status = "cancelled";
            EmploymentApplier.Bump(adjustment, now, approver);
        }
        else
        {
            var run = await db.Set<PayRun>().FirstAsync(r => r.Id == plan.RunId, ct).ConfigureAwait(false);
            run.StageLog = Engine.PayCalculator.Stage(run.StageLog, DeferredStage, now, approver, new Dictionary<string, object?>
            {
                ["adjustmentIds"] = new[] { plan.AdjustmentId },
                ["requestId"] = change.RequestId,
                ["requestedBy"] = change.RequestedBy,
            });
            EmploymentApplier.Bump(run, now, approver);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }
}

/// <summary>The second person's decision on deferring or cancelling an adjustment (kind <c>hrm.retro_adjustment.change</c>; approver needs <see cref="OffCyclePermissions.RetroAdjust"/>).</summary>
internal sealed class RetroAdjustmentChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    public string Kind => RetroAdjustmentService.Kind;

    public string ApprovePermission => OffCyclePermissions.RetroAdjust;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var adjustment = await db.Set<RetroAdjustment>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == plan.AdjustmentId && a.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        return adjustment is not null && await scope.AllowsActionAsync(adjustment, RetroAdjustmentAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        return await RetroAdjustmentService.ApplyAsync(db, plan, change, actor.UserId, clock.UtcNow, apply, ct).ConfigureAwait(false);
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var x = await (from a in db.Set<RetroAdjustment>().AsNoTracking()
                       join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                       join c in db.Set<PayComponent>().AsNoTracking() on a.ComponentId equals c.Id
                       join r in db.Set<PayRun>().AsNoTracking() on a.OriginalRunId equals r.Id
                       where a.Id == plan.AdjustmentId
                       select new { e.EmployeeNo, c.Code, r.RunNo }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (x is null)
        {
            return new HeldChangeDescription(null, []);
        }

        var target = plan.RunId is { } runId ? await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == runId).Select(r => r.RunNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) : null;
        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = x.EmployeeNo, ["ur"] = x.EmployeeNo };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.retro.detail.action", "key", Text: "hrm.pay.retro.action." + plan.Action),
            new HeldChangeDetail("hrm.pay.retro.detail.component", "text", Text: x.Code),
            new HeldChangeDetail("hrm.pay.retro.detail.original_run", "text", Text: x.RunNo),
            .. target is null ? Array.Empty<HeldChangeDetail>() : [new HeldChangeDetail("hrm.pay.retro.detail.deferred_from", "text", Text: target)],
        ]);
    }

    private static RetroAdjustmentService.RetroChangePlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<RetroAdjustmentService.RetroChangePlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
