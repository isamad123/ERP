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
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>Holds and their release (slice S1.39b Build item 8; see <see cref="ISalaryHoldService"/>).</summary>
internal sealed class SalaryHoldService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IHeldChanges held,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog,
    ISettings settings) : ISalaryHoldService
{
    private const string P = "errors.hrm.pay.hold.";
    public const string NotHoldable = P + "run_not_holdable";
    public const string NotCalculated = P + "employee_not_calculated";
    public const string AlreadyHeld = P + "already_held";
    public const string NotActive = P + "not_active";
    public const string ReleaseWaiting = P + "release_waiting";
    public const string ReleaseByHolder = P + "release_by_holder";

    /// <summary>Review S1.39b finding 6 (FR-XM-32): nobody places, asks for or approves the release of a hold on their own pay.</summary>
    public const string OwnPay = P + "own_pay";
    public const string ResultReversed = P + "result_reversed";
    public const string ReasonLong = P + "reason_long";
    public const string ReleaseKind = "hrm.salary_hold.release";
    public const string PayWithUnknown = P + "pay_with_unknown";

    /// <summary>The run statuses a hold may be placed in: before the review, so the approvers see who is held (ruling Q3).</summary>
    public static readonly string[] Holdable = ["created", "inputs_imported", "calculated", "validated"];

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> HoldAsync(Guid runId, SalaryHoldRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.EmploymentId is null)
        {
            errors["employmentId"] = [PersonService.Required];
        }

        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = [PersonService.Required];
        }
        else if (reason.Length > SalaryHoldRequest.MaxReason)
        {
            errors["reason"] = [ReasonLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (!await permissions.HasPermissionAsync(OffCyclePermissions.HoldManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (probe is null || !await scope.AllowsActionAsync(probe, PayRunAccess.Scope, OffCyclePermissions.HoldManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.PayRunId == runId && r.EmploymentId == request.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (result is not null && !await scope.AllowsAsync(result, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var user = actor.UserId;
        if (await OwnPayAsync(db, request.EmploymentId!.Value, user, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnPay);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (!Holdable.Contains(run.Status))
        {
            return PeopleResult.Conflict(NotHoldable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        // S1.62b (review S1.62 finding 2): an expense payment or held-salary release run pays what was decided elsewhere; to stop a payment there, take the employee out of
        // the run before its review (their claims or holds wait for another run, R-738), never hold it.
        // S1.82a: nor an early payment: the person is taken out of the run, and the regular run pays the month.
        if (run.Kind is PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease or PayRunKinds.EarlySalary)
        {
            return PeopleResult.Conflict(NotHoldable, new Dictionary<string, object?> { ["status"] = run.Status, ["kind"] = run.Kind });
        }

        var row = await db.Set<PayRunEmployee>().FirstOrDefaultAsync(e => e.PayRunId == runId && e.EmploymentId == request.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (row is null || result is null)
        {
            return row is null ? PeopleResult.NotFound : PeopleResult.Conflict(NotCalculated, new Dictionary<string, object?> { ["status"] = row.Status });
        }

        if (row.Status == "held")
        {
            return PeopleResult.Conflict(AlreadyHeld);
        }

        if (row.Status != "calculated")
        {
            return PeopleResult.Conflict(NotCalculated, new Dictionary<string, object?> { ["status"] = row.Status });
        }

        var hold = new SalaryHold
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = run.CompanyId,
            EmploymentId = row.EmploymentId,
            Reason = reason!,
            HeldFromRunId = run.Id,
            Status = "active",
            CreatedAt = now,
            CreatedBy = user,
            UpdatedAt = now,
            UpdatedBy = user,
        };
        db.Add(hold);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        row.Status = "held";
        row.HoldId = hold.Id;
        EmploymentApplier.Bump(row, now, user);
        var tracked = await db.Set<PayRun>().FirstAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        tracked.StageLog = Engine.PayCalculator.Stage(tracked.StageLog, "employee_held", now, user, new Dictionary<string, object?> { ["holdId"] = hold.Id, ["employmentId"] = row.EmploymentId });
        EmploymentApplier.Bump(tracked, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { id = hold.Id, status = hold.Status, payRunId = run.Id, employmentId = row.EmploymentId });
    }

    public async Task<PeopleResult> ReleaseAsync(Guid holdId, HoldReleaseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.Required] });
        }

        var payWith = string.IsNullOrWhiteSpace(request.PayWith) ? HoldReleaseModes.NextRegular : request.PayWith.Trim();
        if (payWith is not (HoldReleaseModes.NextRegular or HoldReleaseModes.SeparateRun))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payWith"] = [PayWithUnknown] });
        }

        if (reason.Length > OffCycleReasonRequest.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonLong] });
        }

        if (!await permissions.HasPermissionAsync(OffCyclePermissions.HoldManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var hold = await db.Set<SalaryHold>().AsNoTracking().FirstOrDefaultAsync(h => h.Id == holdId, cancellationToken).ConfigureAwait(false);
        if (hold is null || !await scope.AllowsActionAsync(hold, SalaryHoldAccess.Scope, OffCyclePermissions.HoldManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (hold.Status != "active")
        {
            return PeopleResult.Conflict(NotActive);
        }

        if (await OwnPayAsync(db, hold.EmploymentId, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnPay);
        }

        if ((await held.PendingAsync(ReleaseKind, holdId, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict(ReleaseWaiting);
        }

        // S1.62b: "pay now" (a held_release run) is offered only where the company chose it (hrm.pay.hold_release_mode).
        if (payWith == HoldReleaseModes.SeparateRun && !await SeparateRunOfferedAsync(settings, hold.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(OffCycleRunCreator.SeparateRunOff);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new HoldReleasePlan(hold.Id, hold.CompanyId, payWith), JsonSerializerOptions.Web);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(ReleaseKind, "hrm.salary_holds", hold.Id, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = hold.Id, status = hold.Status, requestId });
    }

    public async Task<PeopleResult> ListAsync(string? status, Guid? payGroupId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("hrm.salary_holds.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var holds = db.Set<SalaryHold>().AsNoTracking().AsQueryable();
        if (status is { Length: > 0 })
        {
            holds = holds.Where(h => h.Status == status);
        }

        holds = await scope.ApplyAsync(holds, SalaryHoldAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await (from h in holds
                          join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          join e in db.Set<Employment>().AsNoTracking() on h.EmploymentId equals e.Id
                          where payGroupId == null || r.PayGroupId == payGroupId
                          orderby h.CreatedAt descending
                          select new { Hold = h, r.RunNo, r.PayGroupId, r.Status, r.CompanyId, p.TaxYear, p.StartDate, p.EndDate, e.EmployeeNo }).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var runIds = rows.Select(x => x.Hold.HeldFromRunId).Distinct().ToList();
        var employmentIds = rows.Select(x => x.Hold.EmploymentId).Distinct().ToList();
        var results = await db.Set<PayResult>().AsNoTracking().Where(x => runIds.Contains(x.PayRunId) && employmentIds.Contains(x.EmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(results, Source, cancellationToken).ConfigureAwait(false);
        var resultIds = results.Select(x => x.Id).ToList();
        var paidWith = await db.Set<PaymentLine>().AsNoTracking().Where(l => resultIds.Contains(l.ResultId) && l.BatchStatus != "cancelled" && l.Status != "failed" && l.Status != "reissued")
            .Join(db.Set<PaymentBatch>().AsNoTracking(), l => l.BatchId, b => b.Id, (l, b) => new { l.ResultId, b.PayRunId, l.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var currentYears = new Dictionary<Guid, int?>();
        var offeredBy = new Dictionary<Guid, bool>();
        var items = new List<Dictionary<string, object?>>();
        var shown = false;
        foreach (var x in rows)
        {
            if (!currentYears.TryGetValue(x.PayGroupId, out var year))
            {
                var today = await applier.TodayAsync(x.CompanyId, now, cancellationToken).ConfigureAwait(false);
                year = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.PayGroupId == x.PayGroupId && p.StartDate <= today && p.EndDate >= today)
                    .Select(p => (int?)p.TaxYear).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                currentYears[x.PayGroupId] = year;
            }

            if (!offeredBy.TryGetValue(x.CompanyId, out var offered))
            {
                offered = await SeparateRunOfferedAsync(settings, x.CompanyId, cancellationToken).ConfigureAwait(false);
                offeredBy[x.CompanyId] = offered;
            }

            var index = results.FindIndex(r => r.PayRunId == x.Hold.HeldFromRunId && r.EmploymentId == x.Hold.EmploymentId);
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = x.Hold.Id,
                ["employmentId"] = x.Hold.EmploymentId,
                ["employeeNo"] = x.EmployeeNo,
                ["reason"] = x.Hold.Reason,
                ["status"] = x.Hold.Status,
                ["heldFromRunId"] = x.Hold.HeldFromRunId,
                ["runNo"] = x.RunNo,
                ["runStatus"] = x.Status,
                ["payGroupId"] = x.PayGroupId,
                ["periodStart"] = x.StartDate,
                ["periodEnd"] = x.EndDate,
                ["taxYear"] = x.TaxYear,
                ["crossesTaxYear"] = x.Hold.Status == "active" && year is { } y && y > x.TaxYear,
                ["heldBy"] = x.Hold.CreatedBy,
                ["heldAt"] = x.Hold.CreatedAt,
                ["releasedBy"] = x.Hold.ReleasedBy,
                ["releasedAt"] = x.Hold.ReleasedAt,
                ["releaseMode"] = x.Hold.ReleaseMode,
                ["releaseRunId"] = x.Hold.ReleaseRunId,
                ["separateRunOffered"] = offered, // review S1.62 finding 7: the release dialog offers "pay now" only where the company chose it
                ["resultId"] = index >= 0 ? results[index].Id : null,
                ["paidInRunId"] = index >= 0 ? paidWith.FirstOrDefault(p => p.ResultId == results[index].Id)?.PayRunId : null,
                ["paymentStatus"] = index >= 0 ? paidWith.FirstOrDefault(p => p.ResultId == results[index].Id)?.Status : null,
            };
            if (index >= 0 && access[index].Of("net") >= FieldAccessLevel.ReadOnly)
            {
                item["net"] = results[index].Net;
                shown = true;
            }

            items.Add(item);
        }

        if (shown)
        {
            // FR-KRN-AUD-02: an answer with salary amounts is recorded in the access log before it leaves.
            await accessLog.RecordAsync("hrm.pay_results", null, ["net"], "view", items.Count(i => i.ContainsKey("net")), cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    /// <summary>The held release: the hold and (S1.62b) how a release after the lock is paid; a request made before S1.62b has none and is paid by the next regular run.</summary>
    internal sealed record HoldReleasePlan(Guid HoldId, Guid CompanyId, string? PayWith = null);

    /// <summary>Whether the company offers "pay now" for a released salary (setting <c>hrm.pay.hold_release_mode</c> = <c>separate_run</c>).</summary>
    internal static async Task<bool> SeparateRunOfferedAsync(ISettings settings, Guid companyId, CancellationToken ct) =>
        (await settings.GetAsync(HoldReleaseModes.SettingKey, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.String } v
        && v.GetString() == HoldReleaseModes.SeparateRun;

    /// <summary>
    /// Applies a release when a second person approves it: the hold must still be active, the approver must not be the person who held it (FR-XM-32; the database refuses
    /// it too) and the held result must not be reversed. Before the run locks the employee goes back to the run; after it the hold is released and the original result
    /// waits for the payment batches of the next regular run of the pay group.
    /// </summary>
    /// <summary>Whether the employment is the user's own, by the person, so an earlier or second one counts (X3, R-3348; review S1.39b finding 6: the subject of a pay change is neither its maker nor its checker, FR-XM-32).</summary>
    internal static Task<bool> OwnPayAsync(HrmDbContext db, Guid employmentId, Guid user, CancellationToken ct) =>
        OwnEmployment.IsAsync(db, employmentId, user, ct);

    internal static async Task<HeldChangeProblem?> ApplyReleaseAsync(HrmDbContext db, HoldReleasePlan plan, HeldChange change, Guid approver, DateTimeOffset now, bool apply, bool separateOffered, CancellationToken ct)
    {
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.salary_holds where id = {plan.HoldId} for update", ct).ConfigureAwait(false);
        }

        var hold = await db.Set<SalaryHold>().FirstOrDefaultAsync(h => h.Id == plan.HoldId && h.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (hold is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (hold.Status != "active")
        {
            return new HeldChangeProblem(NotActive);
        }

        if (await OwnEmployment.SameAsync(db, hold.CreatedBy, approver, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(ReleaseByHolder, Forbidden: true);
        }

        if (await OwnPayAsync(db, hold.EmploymentId, approver, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(OwnPay, Forbidden: true);
        }

        var reversed = await (from x in db.Set<PayResult>().AsNoTracking()
                              join v in db.Set<PayResultReversal>().AsNoTracking() on x.Id equals v.ResultId
                              where x.PayRunId == hold.HeldFromRunId && x.EmploymentId == hold.EmploymentId
                              select v.Id).AnyAsync(ct).ConfigureAwait(false);
        if (reversed)
        {
            return new HeldChangeProblem(ResultReversed);
        }

        // S1.62b: a release that asked to be paid by its own run is applied only while the company still offers it (never silently turned into the next regular run).
        var separate = plan.PayWith == HoldReleaseModes.SeparateRun;
        if (separate && !separateOffered)
        {
            return new HeldChangeProblem(OffCycleRunCreator.SeparateRunOff);
        }

        if (!apply)
        {
            return null;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {hold.HeldFromRunId} for update", ct).ConfigureAwait(false);
        var run = await db.Set<PayRun>().FirstAsync(r => r.Id == hold.HeldFromRunId, ct).ConfigureAwait(false);
        var final = Final.Contains(run.Status);
        if (!final)
        {
            var row = await db.Set<PayRunEmployee>().FirstAsync(e => e.PayRunId == run.Id && e.EmploymentId == hold.EmploymentId, ct).ConfigureAwait(false);
            if (row.Status == "held")
            {
                row.Status = "calculated";
            }

            row.HoldId = null;
            EmploymentApplier.Bump(row, now, approver);
            run.StageLog = Engine.PayCalculator.Stage(run.StageLog, "employee_released", now, approver, new Dictionary<string, object?> { ["holdId"] = hold.Id, ["employmentId"] = hold.EmploymentId });
            EmploymentApplier.Bump(run, now, approver);
        }

        hold.Status = "released";
        hold.ReleasedAt = now;
        hold.ReleasedBy = approver;
        hold.ReleaseMode = final ? (separate ? HoldReleaseModes.SeparateRun : HoldReleaseModes.NextRegular) : null; // a run not yet locked pays its own employee
        EmploymentApplier.Bump(hold, now, approver);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = OffCycleEvents.HoldReleased,
            AggregateType = "hrm.salary_hold",
            AggregateId = hold.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["hold_id"] = hold.Id,
                ["employment_id"] = hold.EmploymentId,
                ["company_id"] = hold.CompanyId,
                ["held_from_run_id"] = hold.HeldFromRunId,
                ["released_by"] = approver,
                ["requested_by"] = change.RequestedBy,
                ["paid_with"] = !final ? "run" : separate ? "separate_run" : "next_run",
            }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = approver }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// The released holds whose original result a payment run of the pay group pays (R-179 ruling: through the normal run): released, of a finalized run of the same
    /// pay group whose period started no later than the paying run's, the result neither reversed nor paid by a line that counts. The paying run itself counts too
    /// (a hold released before its own batches were made).
    /// </summary>
    internal static async Task<List<PayResult>> ReleasedToPayAsync(HrmDbContext db, PayRun paying, CancellationToken ct)
    {
        var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == paying.PayPeriodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
        return await (from h in db.Set<SalaryHold>().AsNoTracking()
                      join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
                      join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                      join x in db.Set<PayResult>().AsNoTracking() on new { RunId = r.Id, h.EmploymentId } equals new { RunId = x.PayRunId, x.EmploymentId }
                      where h.CompanyId == paying.CompanyId && h.Status == "released" && r.PayGroupId == paying.PayGroupId && Final.Contains(r.Status) && p.StartDate <= start
                            // S1.62b: a release for a separate run is paid by its held_release run only (the database refuses a second payment too).
                            && h.ReleaseMode != HoldReleaseModes.SeparateRun && h.ReleaseRunId == null
                            // Review S1.62 finding 9: a hold released before its run locked put the person back in the run, whose own batch pays them; only a
                            // person still held in the finalized run is paid by a later run's batch.
                            && db.Set<PayRunEmployee>().Any(e => e.PayRunId == r.Id && e.EmploymentId == h.EmploymentId && e.Status == "held")
                            && x.Net > 0m
                            && !db.Set<PayResultReversal>().Any(v => v.ResultId == x.Id)
                            && !db.Set<PaymentLine>().Any(l => l.ResultId == x.Id && l.Status != "failed" && l.Status != "reissued" && l.BatchStatus != "cancelled")
                      orderby x.EmploymentId
                      select x).ToListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The second person's decision on a hold's release (kind <c>hrm.salary_hold.release</c>; approver needs <see cref="OffCyclePermissions.HoldApprove"/>).</summary>
internal sealed class SalaryHoldReleaseHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, ISettings settings) : IHeldChangeHandler
{
    public string Kind => SalaryHoldService.ReleaseKind;

    public string ApprovePermission => OffCyclePermissions.HoldApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var hold = await db.Set<SalaryHold>().AsNoTracking().FirstOrDefaultAsync(h => h.Id == plan.HoldId && h.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        return hold is not null && await scope.AllowsActionAsync(hold, SalaryHoldAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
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
        var offered = plan.PayWith == HoldReleaseModes.SeparateRun && await SalaryHoldService.SeparateRunOfferedAsync(settings, plan.CompanyId, ct).ConfigureAwait(false);
        return await SalaryHoldService.ApplyReleaseAsync(db, plan, change, actor.UserId, clock.UtcNow, apply, offered, ct).ConfigureAwait(false);
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var x = await (from h in db.Set<SalaryHold>().AsNoTracking()
                       join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
                       join e in db.Set<Employment>().AsNoTracking() on h.EmploymentId equals e.Id
                       where h.Id == plan.HoldId
                       select new { e.EmployeeNo, r.RunNo, r.Status, h.Reason }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (x is null)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = x.EmployeeNo, ["ur"] = x.EmployeeNo };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.hold.detail.run", "text", Text: x.RunNo),
            new HeldChangeDetail("hrm.pay.hold.detail.reason", "text", Text: x.Reason),
            new HeldChangeDetail("hrm.pay.hold.detail.paid_with", "key", Text: !Final(x.Status) ? "hrm.pay.hold.paid_with.run"
                : plan.PayWith == HoldReleaseModes.SeparateRun ? "hrm.pay.hold.paid_with.separate_run" : "hrm.pay.hold.paid_with.next_run"),
        ]);

        static bool Final(string status) => status is "locked" or "paid" or "posted" or "closed";
    }

    private static SalaryHoldService.HoldReleasePlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<SalaryHoldService.HoldReleasePlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
