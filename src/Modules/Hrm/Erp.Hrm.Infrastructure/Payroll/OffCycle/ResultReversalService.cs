using System.Data.Common;
using System.Globalization;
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
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>The reversal of one result before payment (slice S1.39b Build item 9; see <see cref="IResultReversalService"/>).</summary>
internal sealed class ResultReversalService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IHeldChanges held,
    ICurrentActor actor) : IResultReversalService
{
    private const string P = "errors.hrm.pay.reversal.";

    /// <summary>Review S1.39b finding 6 (FR-XM-32): nobody asks for or approves the reversal of their own result.</summary>
    public const string OwnPay = P + "own_pay";
    public const string RunNotFinal = P + "run_not_final";
    public const string Paid = P + "paid";
    public const string AlreadyReversed = P + "already_reversed";
    public const string LoansRecovered = P + "loans_recovered";
    public const string RetroApplied = P + "retro_applied";
    public const string AdvancePaidOut = P + "advance_paid_out";
    public const string Held = P + "held";

    /// <summary>S1.62b: a result of an expense payment or held-salary release run passes on a decided amount; a mistake before payment is a reopen of that run, never a reversal.</summary>
    public const string PaymentRun = P + "payment_run";
    public const string Waiting = P + "waiting";
    public const string ReasonLong = P + "reason_long";
    public const string Kind = "hrm.pay_result.reverse";

    /// <summary>The run statuses whose results may be reversed: finalized and not yet paid (a posted journal is booked back by the reversal's own event).</summary>
    public static readonly string[] Reversible = ["locked", "posted"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> RequestAsync(Guid resultId, OffCycleReasonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.Required] });
        }

        if (reason.Length > OffCycleReasonRequest.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonLong] });
        }

        if (!await permissions.HasPermissionAsync(OffCyclePermissions.Reverse, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == resultId, cancellationToken).ConfigureAwait(false);
        if (result is null || !await scope.AllowsActionAsync(result, PayResultAccess.Scope, OffCyclePermissions.Reverse, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await SalaryHoldService.OwnPayAsync(db, result.EmploymentId, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(OwnPay);
        }

        if (await RefusalAsync(db, result, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return PeopleResult.Conflict(refused);
        }

        if ((await held.PendingAsync(Kind, resultId, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict(Waiting);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new ReversalPlan(result.Id, result.CompanyId), JsonSerializerOptions.Web);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(Kind, "hrm.pay_results", result.Id, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { resultId = result.Id, requestId });
    }

    public async Task<PeopleResult> ListAsync(Guid? runId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var results = db.Set<PayResult>().AsNoTracking().Where(r => runId == null || r.PayRunId == runId);
        results = await scope.ApplyActionAsync(results, PayResultAccess.Scope, PayRunPermissions.ResultsRead, Source, cancellationToken).ConfigureAwait(false);
        var rows = await (from v in db.Set<PayResultReversal>().AsNoTracking()
                          join x in results on v.ResultId equals x.Id
                          join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                          join e in db.Set<Employment>().AsNoTracking() on x.EmploymentId equals e.Id
                          orderby v.ReversedAt descending
                          select new
                          {
                              v.Id,
                              v.ResultId,
                              v.Reason,
                              v.ApprovedBy,
                              v.ReversedAt,
                              x.EmploymentId,
                              e.EmployeeNo,
                              x.PayRunId,
                              r.RunNo,
                              x.PayPeriodId,
                              CorrectedBy = db.Set<PayResult>().Where(c => c.CorrectsResultId == x.Id).Join(db.Set<PayRun>().Where(cr => cr.Status != "cancelled"), c => c.PayRunId, cr => cr.Id, (c, cr) => (Guid?)cr.Id).FirstOrDefault(),
                          }).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows });
    }

    internal sealed record ReversalPlan(Guid ResultId, Guid CompanyId);

    /// <summary>
    /// Why the result may not be reversed now, or null (FR-XM-27, ruling Q6): its run must be finalized and not paid; no payment line of it may count; never twice; never
    /// when its run's lock recovered a loan installment from it (S1.41, the recovery never changes), applied a retroactive adjustment to it (only the run's reopen lets it
    /// go), paid out an advance with it (the advance is disbursed) or while it is held (release or keep the hold first).
    /// </summary>
    internal static async Task<string?> RefusalAsync(HrmDbContext db, PayResult result, CancellationToken ct)
    {
        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == result.PayRunId, ct).ConfigureAwait(false);
        if (run.Kind == PayRunKinds.FinalSettlement)
        {
            return Settlements.SettlementLocking.ReversalRefused; // S1.43 (ruling Q6): the settlement's lock settled loans and paid out leave; a mistake is an adjustment (FR-XM-27)
        }

        if (run.Kind is PayRunKinds.ExpensePayment or PayRunKinds.HeldRelease)
        {
            return PaymentRun;
        }

        if (await db.Set<PayResultReversal>().AsNoTracking().AnyAsync(v => v.ResultId == result.Id, ct).ConfigureAwait(false))
        {
            return AlreadyReversed;
        }

        // S1.82a (CR-201): an early payment that a locked run already took off is part of that run's result; the person was paid the rest there.
        if (run.Kind == PayRunKinds.EarlySalary && await EarlySalary.EarlySalaryLedger.OfResultAsync(db, result, ct).ConfigureAwait(false) is { } release
            && await EarlySalary.EarlySalaryLedger.BalanceAsync(db, release.Id, ct).ConfigureAwait(false) != release.PaidAmount)
        {
            return EarlySalary.EarlySalaryRuns.Recovered;
        }

        // S1.62b: a held result that a held_release run pays (or reserved) is paid; reversing it would pay the period a second time (the database refuses it too).
        if (await db.Set<SalaryHold>().AsNoTracking().AnyAsync(h => h.HeldFromRunId == result.PayRunId && h.EmploymentId == result.EmploymentId && h.ReleaseRunId != null, ct).ConfigureAwait(false))
        {
            return Paid;
        }

        if (await db.Set<PaymentLine>().AsNoTracking().AnyAsync(l => l.ResultId == result.Id && l.Status != "failed" && l.Status != "reissued" && l.BatchStatus != "cancelled", ct).ConfigureAwait(false))
        {
            return Paid;
        }

        if (!Reversible.Contains(run.Status))
        {
            return run.Status is "paid" or "closed" ? Paid : RunNotFinal;
        }

        if (await Compensation.ProvidentFundPosting.WentAlongAsync(db, run.Id, result.EmploymentId, ct).ConfigureAwait(false))
        {
            return Compensation.FundRefusedException.Moved; // S1.83f (R-2651): its contributions are in another company's fund now
        }

        var recovered = await (from l in db.Set<PayResultLine>().AsNoTracking()
                               join i in db.Set<LoanInstallment>().AsNoTracking() on (Guid?)l.Id equals i.PayResultLineId
                               where l.ResultId == result.Id && i.Status == "deducted"
                               select i.Id).AnyAsync(ct).ConfigureAwait(false);
        if (recovered)
        {
            return LoansRecovered;
        }

        if (await db.Set<RetroAdjustment>().AsNoTracking().AnyAsync(a => a.AppliedInRunId == run.Id && a.EmploymentId == result.EmploymentId && a.Status == "applied", ct).ConfigureAwait(false))
        {
            return RetroApplied;
        }

        if (run.Kind == PayRunKinds.Advance)
        {
            return AdvancePaidOut;
        }

        var heldNow = await (from e in db.Set<PayRunEmployee>().AsNoTracking()
                             join h in db.Set<SalaryHold>().AsNoTracking() on e.HoldId equals h.Id
                             where e.PayRunId == run.Id && e.EmploymentId == result.EmploymentId && h.Status == "active"
                             select h.Id).AnyAsync(ct).ConfigureAwait(false);
        return heldNow ? Held : null;
    }

    /// <summary>
    /// Applies an approved reversal in the decision's transaction: the reversal row (the approver, the reason, the time; the database checks again that no payment line
    /// counts and holds the result against a new line), its payslip superseded, the one-time inputs the result used given back (pending, for any run of the period that
    /// pays them: the correction run), the journal's event of the figures booked back, and a security event of kind <c>override</c> for the FR-XM-32 exception report.
    /// </summary>
    internal static async Task<HeldChangeProblem?> ApplyAsync(HrmDbContext db, ReversalPlan plan, HeldChange change, Guid approver, DateTimeOffset now, DateOnly today, IPayRunStages stages, bool apply, IAuditEvents audit, DbTransaction transaction,
        IReadOnlyList<IStatutoryCalculator> calculators, CancellationToken ct)
    {
        var reason = change.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        if (apply)
        {
            // The period and the later ones of the tax year first, in their order: a run of them that is being locked waits and then sees the reversal, or is locked before it (R-2129, review E3).
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                select 1 from hrm.pay_periods p join hrm.pay_results r on r.id = {plan.ResultId} join hrm.pay_periods own on own.id = r.pay_period_id
                where p.pay_group_id = own.pay_group_id and p.tax_year = own.tax_year and p.start_date >= own.start_date order by p.start_date for no key update of p
                """, ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_results where id = {plan.ResultId} for no key update", ct).ConfigureAwait(false);
        }

        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.ResultId && r.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (result is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (await SalaryHoldService.OwnPayAsync(db, result.EmploymentId, approver, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(OwnPay, Forbidden: true);
        }

        // S1.82a (R-2176): the reversal of an early payment and the lock of the run that takes it off follow each other, so one of them always answers in words.
        if (apply && await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == result.PayRunId, ct).ConfigureAwait(false) is { Kind: PayRunKinds.EarlySalary } early)
        {
            await EarlySalary.EarlySalaryLedger.HoldPeriodAsync(db, early, ct).ConfigureAwait(false);
        }

        if (await RefusalAsync(db, result, ct).ConfigureAwait(false) is { } refused)
        {
            return new HeldChangeProblem(refused);
        }

        if (!apply)
        {
            return null;
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == result.PayRunId, ct).ConfigureAwait(false);
        var reversal = new PayResultReversal
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = result.CompanyId,
            ResultId = result.Id,
            Reason = reason,
            ApprovedBy = approver,
            ReversedAt = now,
            CreatedAt = now,
            CreatedBy = change.RequestedBy,
        };
        db.Add(reversal);
        foreach (var slip in await db.Set<Payslip>().Where(s => s.ResultId == result.Id && s.Status != "superseded").ToListAsync(ct).ConfigureAwait(false))
        {
            slip.Status = "superseded";
            slip.SupersededAt = now;
            EmploymentApplier.Bump(slip, now, approver);
        }

        foreach (var input in await db.Set<PayInput>().Where(i => i.ConsumedByRunId == run.Id && i.EmploymentId == result.EmploymentId && i.Status == "consumed").ToListAsync(ct).ConfigureAwait(false))
        {
            input.Status = "pending";
            input.ConsumedByRunId = null;
            input.ForRunId = null; // a correction run of the period pays it (S1.39b)
            EmploymentApplier.Bump(input, now, approver);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // S1.82a (CR-201): a reversed early payment no longer counts; what a reversed result of the month took off is given back, and the correction run takes it off again.
        // Dated by the company's own day (R-2176).
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            try
            {
                await EarlySalary.EarlySalaryLedger.ReverseAsync(db, result, today, now, approver, ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (EarlySalary.EarlySalaryLedger.BalanceChanged(ex))
            {
                return new HeldChangeProblem(EarlySalary.EarlySalaryRuns.Recovered);
            }
        }
        else
        {
            await EarlySalary.EarlySalaryLedger.ReturnAsync(db, run, result.Id, today, now, approver, ct).ConfigureAwait(false);
        }

        // S1.44b (review H1): the provident fund entries of the reversed result are taken back, so the correction run's lock does not credit them a second time.
        try
        {
            await Compensation.ProvidentFundPosting.ReverseResultAsync(db, run, result.Id, now, approver, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { ConstraintName: "ck_provident_fund_ledger_balance" })
        {
            return new HeldChangeProblem("errors.hrm.fund.reversal_withdrawn");
        }
        catch (Compensation.FundRefusedException refusedByFund)
        {
            return new HeldChangeProblem(refusedByFund.ErrorKey);
        }

        // S1.83b (R-2143): differences already worked out for the period compare with a result that no longer stands: they are taken back, for the correction run pays the month whole.
        if (run.Kind is PayRunKinds.Regular or PayRunKinds.Correction)
        {
            await new Retro.RetroTrueUp(db, calculators).RunAsync(result.EmploymentId, DateOnly.MinValue, run.PayPeriodId, new Retro.RetroCause(RetroRules.Causes.Lock, run.Id), approver, now, write: true, adjust: null, ct)
                .ConfigureAwait(false);
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var totals = await Stages.PayRunFinalizeService.TotalsOfAsync(db, run, result.Id, ct).ConfigureAwait(false);
        var payload = new Dictionary<string, object?>(totals, StringComparer.Ordinal)
        {
            ["reversal_id"] = reversal.Id,
            ["result_id"] = result.Id,
            ["pay_run_id"] = run.Id,
            ["run_no"] = run.RunNo,
            ["company_id"] = run.CompanyId,
            ["pay_group_id"] = run.PayGroupId,
            ["pay_period_id"] = run.PayPeriodId,
            ["period_end"] = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["payment_date"] = period.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["currency_code"] = run.CurrencyCode,
            ["kind"] = run.Kind,
            ["requested_by"] = change.RequestedBy,
            ["approved_by"] = approver,
        };
        if (run.Kind == PayRunKinds.EarlySalary && await EarlySalary.EarlySalaryReads.ReleaseDateAsync(db, run.Id, ct).ConfigureAwait(false) is { } releaseDate)
        {
            payload["release_date"] = releaseDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); // the journal booked the payment on this date
        }

        payload.Remove("totals"); // the event carries the figures by component and allocation only (the journal), never the employee's own net
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = OffCycleEvents.ResultReversed,
            AggregateType = PayRunEvents.AggregateType,
            AggregateId = run.Id,
            Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = approver }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.RecordAsync("hrm.pay_result.reversed", "hrm.pay_result", result.Id, new
        {
            kind = "override",
            permission = OffCyclePermissions.Reverse,
            pay_run_id = run.Id,
            run_no = run.RunNo,
            result_id = result.Id,
            reversal_id = reversal.Id,
            reason,
            requested_by = change.RequestedBy,
            approved_by = approver,
            request_id = change.RequestId,
        }, transaction, ct).ConfigureAwait(false);

        // S1.82a (R-2170): when nothing of the early run is left to pay (everybody else is paid already, or nobody is left), no payment will ever complete it: it is paid now, or its month could
        // never close.
        if (run.Kind == PayRunKinds.EarlySalary && await Payments.PaymentBatchService.SettledAsync(db, run.Id, ct).ConfigureAwait(false))
        {
            await stages.MarkPaidAsync(run.Id, approver, transaction, ct).ConfigureAwait(false);
        }

        return null;
    }
}

/// <summary>The second person's decision on a reversal (kind <c>hrm.pay_result.reverse</c>; the approver also needs <see cref="OffCyclePermissions.Reverse"/>, ruling Q6).</summary>
internal sealed class ResultReversalHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IAuditEvents audit) : IHeldChangeHandler
{
    public string Kind => ResultReversalService.Kind;

    public string ApprovePermission => OffCyclePermissions.Reverse;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.ResultId && r.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        return result is not null && await scope.AllowsActionAsync(result, PayResultAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var today = await ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(plan.CompanyId, now, ct).ConfigureAwait(false);
        var stages = ActivatorUtilities.CreateInstance<Stages.PayRunStages>(services, db); // on the decision's own connection
        var problem = await ResultReversalService.ApplyAsync(db, plan, change, actor.UserId, now, today, stages, apply, audit, transaction,
            [.. services.GetServices<IStatutoryCalculator>().OrderBy(c => c.Code, StringComparer.Ordinal)], ct).ConfigureAwait(false);
        if (problem is null && apply)
        {
            // The claims the result paid wait again: what the company paid to the card issuer meanwhile comes off them first (review S1.75d M1).
            var person = await db.Set<PayResult>().AsNoTracking().Where(r => r.Id == plan.ResultId).Select(r => r.EmploymentId).FirstAsync(ct).ConfigureAwait(false);
            await Expenses.ExpenseSettlement.RetryLateAsync(db, [person], today, now, actor.UserId, ct).ConfigureAwait(false);
        }

        return problem;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var x = await (from r in db.Set<PayResult>().AsNoTracking()
                       join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                       join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                       where r.Id == plan.ResultId
                       select new { e.EmployeeNo, run.RunNo }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (x is null)
        {
            return new HeldChangeDescription(null, []);
        }

        var subject = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = x.EmployeeNo, ["ur"] = x.EmployeeNo };
        return new HeldChangeDescription(subject,
        [
            new HeldChangeDetail("hrm.pay.reversal.detail.run", "text", Text: x.RunNo),
            new HeldChangeDetail("hrm.pay.reversal.detail.effect", "key", Text: "hrm.pay.reversal.detail.effect_text"),
        ]);
    }

    private static ResultReversalService.ReversalPlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<ResultReversalService.ReversalPlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
