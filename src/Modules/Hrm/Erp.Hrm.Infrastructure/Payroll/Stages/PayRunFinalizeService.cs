using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Setup;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// The stages of a run after its approval (slice S1.38b Build items 6 to 8 and 10; FR-HRM-PAY-10, -14, -30, -33, BR-10, FR-XM-05, -26, -27, -32, FR-ADM-ONB-03). Every
/// move holds the run row (<c>for update</c>), checks the status again under it, appends {stage, by, at, facts} to the stage log (never an amount) and keeps the
/// employees' copy of the status in step (excluded rows keep <c>cancelled</c>). The database is the second barrier: a locked run's results never change, a locked
/// run only moves forward or back by the recorded reopen, and a closed period takes nothing new (rules.yaml S1.38b).
/// </summary>
internal sealed class PayRunFinalizeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IGoLiveGate goLive,
    IHeldChanges held,
    ILoanRecoveryPosting loans,
    Erp.Hrm.Contracts.Compensation.IProvidentFundPosting providentFund,
    PayRunStageService stages,
    IPayRunStages payStages,
    IEnumerable<IStatutoryCalculator> calculators,
    IServiceProvider services) : IPayRunFinalizeService
{
    /// <summary>The module whose go-live milestone allows payroll finalization (S1.18 ruling Q4; the HR set-up manifest names the action).</summary>
    public const string GoLiveModule = "hrm";

    /// <summary>The go-live action of the HR set-up manifest that this lock is.</summary>
    public const string GoLiveAction = "payroll_finalization";

    public const string NotLockable = "errors.hrm.pay.run.not_lockable";
    public const string NotLive = "errors.hrm.pay.run.not_live";
    public const string ChangedSinceApproval = "errors.hrm.pay.run.changed_since_approval";
    public const string BlockingAtLock = "errors.hrm.pay.run.blocking_at_lock";
    public const string InputsSinceCalculation = "errors.hrm.pay.run.inputs_since_calculation";
    public const string PendingInputs = "errors.hrm.pay.run.pending_inputs";

    /// <summary>S1.39a: a retroactive adjustment the results used was applied by another run or cancelled since the calculation; the run is calculated again.</summary>
    public const string RetroChanged = "errors.hrm.pay.run.retro_changed";

    /// <summary>S1.39b: an advance the run's results pay was paid out or cancelled since the calculation; the run is calculated again to leave it out.</summary>
    public const string AdvanceChanged = "errors.hrm.pay.run.advance_changed";

    /// <summary>S1.75b (review H1, R-2180): a loan installment the results deducted moved with its borrower, or was changed, since the calculation; the run goes back to calculated.</summary>
    public const string LoanChanged = "errors.hrm.pay.run.loan_changed";

    /// <summary>S1.83b (R-2129): another run was locked, reopened, worked out again or reversed since the calculation, so the tax year to date of the results is not the one that stands; the run is calculated again.</summary>
    public const string YearToDateChanged = "errors.hrm.pay.run.year_to_date_changed";

    /// <summary>S1.39b (FR-XM-27): the period has a reversed result that no correction run has paid again yet; it closes once the correction run is closed.</summary>
    public const string ReversalUncorrected = "errors.hrm.pay.run.reversal_uncorrected";

    /// <summary>R-3612: one-time inputs of the run's employees, or cancellations of them, wait for a payroll manager. The run stays approved: it is locked once they are decided.</summary>
    public const string InputsWaiting = "errors.hrm.pay.run.inputs_waiting";
    public const string NotReopenable = "errors.hrm.pay.run.not_reopenable";
    public const string ReopenAfterPayment = "errors.hrm.pay.run.reopen_after_payment";
    public const string ReopenLoansRecovered = "errors.hrm.pay.run.reopen_loans_recovered";

    /// <summary>S1.39b (review finding 4): an advance run whose lock paid advances out is final: the payout never changes, so a correction is an adjustment or a correction run.</summary>
    public const string ReopenAdvancesPaid = "errors.hrm.pay.run.reopen_advances_paid";

    /// <summary>S1.39b (review finding 9, FR-XM-27): a run with a reversed result is final; the reversal's correction run pays the period again.</summary>
    public const string ReopenReversed = "errors.hrm.pay.run.reopen_reversed";
    public const string ReopenWaiting = "errors.hrm.pay.run.reopen_waiting";

    /// <summary>S1.62b (review S1.62 finding 1): a held salary of the run is reserved or paid by a held_release run; the run stays final.</summary>
    public const string ReopenReleased = "errors.hrm.pay.run.reopen_released";
    public const string ReasonLong = "errors.hrm.pay.run.reason_long";
    public const string NotClosable = "errors.hrm.pay.run.not_closable";
    public const string OtherRunsOpen = "errors.hrm.pay.run.other_runs_open";

    /// <summary>The held-change kind of a reopen (FR-HRM-PAY-14: maker-checker).</summary>
    public const string ReopenKind = "hrm.pay_run.reopen";

    private DbContextScopeSource Source => new(db);

    // ================================================================== lock and finalize (Build item 6)

    public async Task<PeopleResult> LockAsync(Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            return await LockOnceAsync(runId, cancellationToken).ConfigureAwait(false);
        }
        catch (Compensation.FundRefusedException e)
        {
            // S1.83f (R-2651, R-2652): a contribution its fund cannot take is never left out in silence. Nothing of this lock was saved; the answer names the employees.
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(e.ErrorKey, new Dictionary<string, object?> { ["employees"] = e.Employees });
        }
        catch (DbUpdateException e) when (EarlySalary.EarlySalaryLedger.BalanceChanged(e))
        {
            // S1.82a (R-2176): another run took the same early payment off, or it was written off, between this lock's check and its ledger entry. Nothing of this lock was saved; asked again, it
            // reads the new balance and sends the run back in words.
            db.ChangeTracker.Clear();
            return await LockOnceAsync(runId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when ((e as Npgsql.PostgresException ?? e.InnerException as Npgsql.PostgresException) is { SqlState: Npgsql.PostgresErrorCodes.DeadlockDetected })
        {
            // Part G29 (R-3931): somebody moved a claim by hand in the very moment this lock moved it on. Nothing of this lock was saved; asked again, it finds the claim where that person put it.
            db.ChangeTracker.Clear();
            return await LockOnceAsync(runId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PeopleResult> LockOnceAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (probe, refusal) = await RunAsync(runId, PayRunPermissions.Run, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (probe!.Status != "approved")
        {
            return PeopleResult.Conflict(NotLockable, new Dictionary<string, object?> { ["status"] = probe.Status });
        }

        // FR-ADM-ONB-03, S1.18 ruling Q4 and S1.38 ruling Q6: finalization needs the company's payroll go-live; calculation and validation do not (rehearsals).
        if (!await goLive.IsLiveAsync(GoLiveModule, probe.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(NotLive, new Dictionary<string, object?> { ["module"] = GoLiveModule, ["action"] = GoLiveAction });
        }

        var user = actor.UserId;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var run = await HoldAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run.Status != "approved" || run.RowVersion != probe.RowVersion)
        {
            return PeopleResult.Conflict(NotLockable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        // S1.82a (R-2104): this lock and the lock of an early salary run of the same days follow each other.
        await EarlySalary.EarlySalaryLedger.HoldPeriodAsync(db, run, cancellationToken).ConfigureAwait(false);
        // S1.83b (R-2129): so do the locks of one period's runs, whatever their kind: the second sees what the first locked.
        var now = clock.UtcNow; // read after the wait: the times of a period's locks are in the order the locks were given (R-2149)

        // S1.43 (FR-XM-29): a final-settlement run locks only when every leaver's settlement is approved and the run worked out exactly its lines.
        if (await Settlements.SettlementLocking.NotReadyAsync(db, run, cancellationToken).ConfigureAwait(false) is { Count: > 0 } notReady)
        {
            // Review S1.43 findings 4 and 5: the first reason in the server's words (not approved, run stale, a loan changed, the net changed), with every leaver concerned.
            var facts = new Dictionary<string, object?>(notReady[0].Facts) { ["employmentIds"] = notReady.Select(n => n.EmploymentId).Take(100).ToList() };
            return PeopleResult.Conflict(notReady[0].Key, facts);
        }

        // R-3612: an entry or a cancellation nobody has decided is in no result, and once the run is locked no run could pay it. Nothing of the run changes: it stays approved, and is locked when the
        // payroll manager rejected what waits; what they approve sends it back below, like any input that came after the calculation. Somebody whose salary is on hold is asked about like everybody
        // else: their result is paid unchanged after the release.
        var paid = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && e.Status != "excluded").Select(e => e.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (await Engine.PayInputsHeld.OfRunAsync(db, services, run, paid, cancellationToken).ConfigureAwait(false) is { Count: > 0 } undecided)
        {
            var first = undecided.Take(100).ToList();
            var waitFor = await db.Set<Employment>().AsNoTracking().Where(e => first.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            return PeopleResult.Conflict(InputsWaiting, new Dictionary<string, object?> { ["status"] = run.Status, ["employees"] = undecided.Count, ["employeeNumbers"] = waitFor });
        }

        // The results must be those the approvers saw (fingerprint of every result id and row version in the approved stage), and no blocking flag may have
        // appeared since validation (review S1.38a finding 4: an account ended, a payment by another run, a negative net; BR-10).
        var approved = PayRunStageService.LastEntry(run.StageLog, "approved")?["resultsFingerprint"]?.GetValue<string>();
        var fingerprint = await PayRunStageService.FingerprintAsync(db, run.Id, cancellationToken).ConfigureAwait(false);
        // Review S1.39b finding 7: a held employee is validated with the run (the result is paid unchanged after the release), so a blocking flag of theirs blocks it too.
        var rows = await db.Set<PayRunEmployee>().Where(e => e.PayRunId == runId && e.Status != "excluded").ToListAsync(cancellationToken).ConfigureAwait(false);
        var computed = await stages.FlagsOfAsync(run, rows, cancellationToken).ConfigureAwait(false);
        var blocked = new List<(PayRunEmployee Row, string[] Merged)>();
        foreach (var row in rows)
        {
            var merged = PayFlags.Merge(computed.GetValueOrDefault(row.EmploymentId) ?? [], row.ValidationFlags);
            if (PayFlags.Open(merged).Any(PayFlags.Stops))
            {
                blocked.Add((row, merged));
            }
        }

        // A one-time input (a bonus, an expense claim paid through payroll) that reached the period after the calculation is not in the results; once the run is
        // locked no run could pay it (review S1.38b finding 1), so the run is calculated again to take it.
        // S1.39b: an input reserved for another run is that run's; an off-cycle run waits only for its own (a bonus run never for the regular run's inputs). Every source counts,
        // expense claims included (review S1.39b finding 1: a claim approved after the calculation must send the run back, never be stranded in a final period).
        var periodInputs = db.Set<PayInput>().AsNoTracking().Where(i => i.PayPeriodId == run.PayPeriodId && i.Status == "pending"
                             && db.Set<PayRunEmployee>().Any(e => e.PayRunId == run.Id && e.EmploymentId == i.EmploymentId && e.Status != "excluded")); // R-3612: a held result is paid as it was locked, so it takes them too
        var pending = await Engine.PayInputRowsProvider.Takeable(periodInputs, run.Id, PayRunKinds.PaysPeriod(run.Kind)).CountAsync(cancellationToken).ConfigureAwait(false);
        // S1.39b: an advance this run pays must still be approved and unpaid (another run or a payout by hand took it): the run is calculated again to leave it out.
        var advanceChanged = run.Kind == PayRunKinds.Advance ? await OffCycle.AdvanceInputProvider.ChangedAsync(db, run.Id, cancellationToken).ConfigureAwait(false) : 0;
        // S1.39a: the retroactive adjustments the results used must all still be pending (taken for update): one applied by another run since, or cancelled, would be
        // paid twice or paid while withdrawn (FR-HRM-PAY-16), so the run is calculated again to leave it out.
        // S1.82a (R-2102): an early salary run only projects them, so it applies none.
        var retroUsed = run.Kind == PayRunKinds.EarlySalary ? [] : await Retro.RetroLocking.UsedAsync(db, run.Id, cancellationToken).ConfigureAwait(false);
        var retroChanged = await Retro.RetroLocking.ChangedAsync(db, retroUsed, cancellationToken).ConfigureAwait(false);
        // S1.39b (review finding 5): an adjustment the results used but that was deferred from this run since its calculation is changed too: the lock never pays it.
        var deferred = Retro.RetroInputProvider.Deferred(run.StageLog);
        retroChanged += retroUsed.Count(deferred.Contains);
        // S1.82a (CR-201): an early run needs the pay group's switch and a period not yet final for its people; a run that pays the period takes off exactly what the ledger still holds.
        var paidPeriod = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var earlyProblem = run.Kind == PayRunKinds.EarlySalary ? await EarlySalary.EarlySalaryLedger.LockProblemAsync(db, run, paidPeriod, cancellationToken).ConfigureAwait(false)
            : await EarlySalary.EarlySalaryLedger.ChangedAsync(db, run, paidPeriod, cancellationToken).ConfigureAwait(false) > 0 ? EarlySalary.EarlySalaryRuns.Changed : null;
        // S1.75b (review H1): every loan installment the results deducted must still be open and name its line, else the salary loses an amount no loan gets.
        var loansChanged = await LoanLocking.ChangedAsync(db, run, [.. calculators.OrderBy(c => c.Code, StringComparer.Ordinal)], cancellationToken).ConfigureAwait(false);
        // S1.83b (R-2129): the tax year to date the results used must still stand; an early salary run is in nobody's year to date and its own tax is provisional.
        var yearChanged = await YearToDateAtLock.ChangedAsync(db, run, rows, cancellationToken).ConfigureAwait(false);
        if (approved is null || approved != fingerprint || pending > 0 || retroChanged > 0 || advanceChanged > 0 || loansChanged > 0 || yearChanged.Count > 0 || earlyProblem is not null || blocked.Count > 0)
        {
            // The run cannot be finalized as approved: it goes back to calculated with the new flags and its approval let go, so it is fixed (or recalculated),
            // validated and approved again (nothing is approved by itself, FR-XM-32). The refusal is recorded in the stage log.
            var cause = approved is null || approved != fingerprint ? ChangedSinceApproval : pending > 0 ? InputsSinceCalculation : retroChanged > 0 ? RetroChanged
                : advanceChanged > 0 ? AdvanceChanged : loansChanged > 0 ? LoanChanged : yearChanged.Count > 0 ? YearToDateChanged : earlyProblem ?? BlockingAtLock;
            var concerned = yearChanged.Take(100).ToList();
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => concerned.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (row, merged) in blocked)
            {
                row.ValidationFlags = merged;
                EmploymentApplier.Bump(row, now, user);
            }

            var counts = PayFlags.All.Where(PayFlags.Stops).ToDictionary(f => f, f => blocked.Count(b => PayFlags.Open(b.Merged).Contains(f, StringComparer.Ordinal)));
            run.Status = "calculated";
            run.WorkflowInstanceId = null;
            run.StageLog = PayCalculator.Stage(run.StageLog, "lock_refused", now, user, new Dictionary<string, object?>
            {
                ["cause"] = cause,
                ["pendingInputs"] = pending,
                ["retroChanged"] = retroChanged,
                ["loansChanged"] = loansChanged,
                ["yearToDateChanged"] = yearChanged.Count,
                ["blocking"] = blocked.Count,
                ["flags"] = counts,
                ["resultsFingerprint"] = fingerprint,
            });
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PayRunStageService.MirrorAsync(db, run, now, user, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return PeopleResult.Conflict(cause, new Dictionary<string, object?>
            {
                ["status"] = run.Status,
                ["pendingInputs"] = pending,
                ["retroChanged"] = retroChanged,
                ["loansChanged"] = loansChanged,
                ["blocking"] = blocked.Count,
                ["flags"] = counts,
                ["yearToDateChanged"] = yearChanged.Count,
                ["employeeNumbers"] = numbers,
                ["employmentIds"] = blocked.Select(b => b.Row.EmploymentId).Concat(yearChanged).Distinct().Take(100).ToList(),
            });
        }

        run.Status = "locked";
        run.StageLog = PayCalculator.Stage(run.StageLog, "locked", now, user, new Dictionary<string, object?>
        {
            ["resultsFingerprint"] = fingerprint,
            ["employees"] = run.EmployeeCount,
            ["retroApplied"] = retroUsed.Count,
        });
        EmploymentApplier.Bump(run, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PayRunStageService.MirrorAsync(db, run, now, user, cancellationToken).ConfigureAwait(false);

        // Part G29 (R-3931): a claim that waits for this month for somebody the run left out goes to the next one, before anybody has to look for it.
        var today = await ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(run.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var claimsMoved = await Expenses.ClaimsMovingOn.AtLockAsync(db, services, run, today, now, user, cancellationToken).ConfigureAwait(false);
        if (claimsMoved > 0)
        {
            run.StageLog = PayCalculator.Stage(run.StageLog, "claims_moved", now, user, new Dictionary<string, object?> { ["claims"] = claimsMoved });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        // S1.62b: the holds a held-release run pays are paid by it (released_paid), in this transaction.
        var holdsPaid = await OffCycle.PaymentRunSources.LockedAsync(db, run, now, user, cancellationToken).ConfigureAwait(false);

        // S1.39a: the retroactive adjustments the results paid become applied in this run, once (FR-HRM-PAY-16; database rule hrm.tg_retro_adjustments_apply_once).
        await Retro.RetroLocking.ApplyAsync(db, run.Id, retroUsed, now, user, cancellationToken).ConfigureAwait(false);

        // Review S1.39a findings 1 and 2: the period is worked out again for employees whose facts changed after the snapshot or whose period already carries
        // adjustments, so a cause that came while the run was open is never lost and a difference the run now pays itself is taken back. Only a regular run pays the
        // period that the adjustments compare with (S1.39b), or the correction run that paid a reversed result again (S1.83b, R-2143).
        if (run.Kind is PayRunKinds.Regular or PayRunKinds.Correction)
        {
            await Retro.RetroLocking.TrueUpAtLockAsync(db, run, [.. calculators.OrderBy(c => c.Code, StringComparer.Ordinal)], now, user, cancellationToken).ConfigureAwait(false);
        }

        // S1.41: the loan ledger gets the recoveries of the installments the run took, in this transaction (they never change afterwards).
        var posted = await loans.PostRunAsync(run.Id, cancellationToken).ConfigureAwait(false);
        // S1.44b: the provident fund's ledger gets the run's employee and employer shares in the same transaction (a correction is a later entry, never a change).
        var fund = await providentFund.PostRunAsync(run.Id, cancellationToken).ConfigureAwait(false);
        var totals = await FinalizedTotalsAsync(run, cancellationToken).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, cancellationToken).ConfigureAwait(false);

        // S1.43: what the settlements of a final-settlement run recovered (loans and advances settled) and paid out (leave), in this transaction.
        var settled = await Settlements.SettlementLocking.PostAsync(db, run, period.PaymentDate, now, user, cancellationToken).ConfigureAwait(false);
        if (settled.Count > 0)
        {
            run.StageLog = PayCalculator.Stage(run.StageLog, "settlement_posted", now, user, settled);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        // S1.82a (CR-201): an early run opens the ledger of what it paid; the run that pays the period enters what it took off.
        var released = run.Kind == PayRunKinds.EarlySalary ? await EarlySalary.EarlySalaryLedger.ReleaseAsync(db, run, now, user, cancellationToken).ConfigureAwait(false) : 0;
        var earlyRecovered = await EarlySalary.EarlySalaryLedger.RecoverAsync(db, run, period.PaymentDate, now, user, cancellationToken).ConfigureAwait(false);

        // S1.39b: the advances an advance run paid are paid out (S1.41's disbursement), dated by the period's payment date, in this transaction.
        var advances = run.Kind == PayRunKinds.Advance ? await OffCycle.AdvanceInputProvider.PayOutAsync(db, run, period.PaymentDate, now, user, cancellationToken).ConfigureAwait(false) : 0;
        var extra = new Dictionary<string, object?>(totals)
        {
            ["kind"] = run.Kind,
            ["provident_fund"] = new { entries = fund.Entries, opened = fund.Opened, unplaced = fund.Unplaced }, // review M4: contributions of a closed account were not posted
            ["currency_code"] = run.CurrencyCode,
            ["period_start"] = Iso(period.StartDate),
            ["period_end"] = Iso(period.EndDate),
            ["payment_date"] = Iso(period.PaymentDate),
            ["locked_by"] = user,
            ["loans"] = new Dictionary<string, object?> { ["recovered"] = posted.Recovered, ["skipped"] = posted.Skipped, ["settled"] = posted.Settled },
            ["advances_paid_out"] = advances,
            ["holds_paid"] = holdsPaid,
            ["early_releases"] = new Dictionary<string, object?> { ["released"] = released, ["recovered"] = earlyRecovered },
        };
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            extra["release_date"] = Iso(await EarlySalary.EarlySalaryReads.ReleaseDateAsync(db, run.Id, cancellationToken).ConfigureAwait(false) ?? period.PaymentDate); // the journal's date
        }

        await PayRunStageService.PublishAsync(db, run, PayRunEvents.Finalized, now, user, extra, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
        {
            ["id"] = run.Id,
            ["runNo"] = run.RunNo,
            ["status"] = run.Status,
            ["employeeCount"] = run.EmployeeCount,
            ["loans"] = new Dictionary<string, object?> { ["recovered"] = posted.Recovered, ["skipped"] = posted.Skipped, ["settled"] = posted.Settled },
            ["claimsMoved"] = claimsMoved,
            ["rowVersion"] = run.RowVersion,
        });
    }

    /// <summary>
    /// The totals of the finalized event (FR-HRM-PAY-30): the run's totals, each component's total and each component's total by department, cost centre and project
    /// of the lines' cost allocation. The database sums the lines by component and allocation; the split by shares is <see cref="PayAllocationRules"/>.
    /// </summary>
    private Task<Dictionary<string, object?>> FinalizedTotalsAsync(PayRun run, CancellationToken ct) => TotalsOfAsync(db, run, null, ct);

    /// <summary>The totals of a run's results, or of one result (S1.39b: the reversal of one result before payment books the same figures back, FR-XM-27).</summary>
    internal static async Task<Dictionary<string, object?>> TotalsOfAsync(HrmDbContext db, PayRun run, Guid? resultId, CancellationToken ct)
    {
        var sums = await db.Database.SqlQuery<AllocatedSumRow>($"""
            select l.component_id as "ComponentId", l.cost_allocation::text as "Allocation", sum(l.amount) as "Amount"
            from hrm.pay_result_lines l
            join hrm.pay_results r on r.company_id = l.company_id and r.id = l.result_id
            where r.company_id = {run.CompanyId} and r.pay_run_id = {run.Id} and ({resultId}::uuid is null or r.id = {resultId})
            group by l.component_id, l.cost_allocation::text
            """).ToListAsync(ct).ConfigureAwait(false);
        var results = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id && (resultId == null || r.Id == resultId)).GroupBy(_ => 1)
            .Select(g => new { Gross = g.Sum(r => r.Gross), Deductions = g.Sum(r => r.Deductions), Net = g.Sum(r => r.Net), Employer = g.Sum(r => r.EmployerCost), Count = g.Count() })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var componentIds = sums.Select(s => s.ComponentId).Distinct().ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => new { c.Code, c.Kind }, ct).ConfigureAwait(false);
        var byAllocation = PayAllocationRules.Totals(sums.Select(s => new PayAllocatedSum(s.ComponentId, s.Allocation, s.Amount)));
        return new Dictionary<string, object?>
        {
            ["totals"] = new Dictionary<string, object?>
            {
                ["gross"] = results?.Gross ?? 0m,
                ["deductions"] = results?.Deductions ?? 0m,
                ["net"] = results?.Net ?? 0m,
                ["employer_cost"] = results?.Employer ?? 0m,
                ["results"] = results?.Count ?? 0,
            },
            ["by_component"] = sums.GroupBy(s => s.ComponentId).OrderBy(g => components.GetValueOrDefault(g.Key)?.Code, StringComparer.Ordinal).Select(g => new Dictionary<string, object?>
            {
                ["component_id"] = g.Key,
                ["code"] = components.GetValueOrDefault(g.Key)?.Code,
                ["kind"] = components.GetValueOrDefault(g.Key)?.Kind,
                ["amount"] = g.Sum(s => s.Amount),
            }).ToList(),
            ["by_allocation"] = byAllocation.Select(t => new Dictionary<string, object?>
            {
                ["component_id"] = t.ComponentId,
                ["department_id"] = t.DepartmentId,
                ["cost_center_ref"] = t.CostCenterRef,
                ["project"] = t.Project,
                ["amount"] = t.Amount,
            }).ToList(),
        };
    }

    // ================================================================== reopen (Build item 7)

    public async Task<PeopleResult> ReopenAsync(Guid runId, PayRunReopenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.Required] });
        }

        if (reason.Length > PayRunReopenRequest.MaxReason)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonLong] });
        }

        var (probe, refusal) = await RunAsync(runId, PayRunPermissions.Reopen, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (await ReopenRefusalAsync(db, probe!, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if ((await held.PendingAsync(ReopenKind, runId, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            return PeopleResult.Conflict(ReopenWaiting);
        }

        var user = actor.UserId;
        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var run = await HoldAsync(runId, cancellationToken).ConfigureAwait(false);
        if (run.RowVersion != probe!.RowVersion)
        {
            return PeopleResult.Conflict(NotReopenable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var payload = JsonSerializer.Serialize(new PayRunReopenPlan(run.Id, run.CompanyId), JsonSerializerOptions.Web);
        var requestId = await held.SubmitAsync(new HeldChangeRequest(ReopenKind, "hrm.pay_runs", run.Id, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);

        // The request is in the run's log (the log of a locked run only grows; the run itself waits unchanged for the second person).
        run.StageLog = PayCalculator.Stage(run.StageLog, "reopen_requested", now, user, new Dictionary<string, object?> { ["requestId"] = requestId, ["reason"] = reason });
        EmploymentApplier.Bump(run, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new Dictionary<string, object?>
        {
            ["id"] = run.Id,
            ["status"] = run.Status,
            ["requestId"] = requestId,
            ["rowVersion"] = run.RowVersion,
        });
    }

    /// <summary>
    /// Why a run cannot be reopened now (ruling Q3), or null: only a locked run, before any payment line of it is in a batch that is not cancelled (S1.40) and before
    /// it was paid or posted (S1.45); and not when its lock recovered loan installments (S1.41: a recovered installment never changes, R-335). After that the
    /// correction is an adjustment or an off-cycle run (FR-XM-27).
    /// </summary>
    public static async Task<PeopleResult?> ReopenRefusalAsync(HrmDbContext db, PayRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(run);
        var paidOrPosted = PayCalculator.Entries(run.StageLog).Any(e => e["stage"]?.GetValue<string>() is PayCloseRules.Paid or PayCloseRules.Posted);
        if (run.Status is "paid" or "posted" or "closed" || paidOrPosted
            || await db.Set<PaymentLine>().AsNoTracking().AnyAsync(l => l.CompanyId == run.CompanyId && l.SourceRunId == run.Id && l.BatchStatus != "cancelled", ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ReopenAfterPayment, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        if (run.Status != "locked")
        {
            return PeopleResult.Conflict(NotReopenable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var recovered = await (from x in db.Set<PayResult>().AsNoTracking()
                               join l in db.Set<PayResultLine>().AsNoTracking() on new { x.CompanyId, ResultId = x.Id } equals new { l.CompanyId, l.ResultId }
                               join i in db.Set<LoanInstallment>().AsNoTracking() on new { l.CompanyId, Line = (Guid?)l.Id } equals new { i.CompanyId, Line = i.PayResultLineId }
                               where x.CompanyId == run.CompanyId && x.PayRunId == run.Id && i.Status == "deducted"
                               select i.Id).CountAsync(ct).ConfigureAwait(false);
        if (recovered > 0)
        {
            return PeopleResult.Conflict(ReopenLoansRecovered, new Dictionary<string, object?> { ["installments"] = recovered });
        }

        // S1.82a (CR-201 control 8): an early salary run is never reopened (the database refuses it too); a mistake before payment is a reversal, one after it is balanced at month end.
        if (run.Kind == PayRunKinds.EarlySalary)
        {
            return PeopleResult.Conflict(EarlySalary.EarlySalaryRuns.NoReopen);
        }

        // S1.39b (review finding 4): the lock of an advance run paid its advances out (S1.41's ledger, never changed), so the run is never calculated again.
        // S1.43 (ruling Q6): a final-settlement run's lock settled loans and paid out leave; its correction is an adjustment, never a reopen (FR-XM-27).
        if (run.Kind == PayRunKinds.FinalSettlement)
        {
            return PeopleResult.Conflict(Settlements.SettlementLocking.ReopenRefused);
        }

        if (run.Kind == PayRunKinds.Advance && (await OffCycle.AdvanceInputProvider.PaidByAsync(db, run.Id, ct).ConfigureAwait(false)).Count is > 0 and var paidOut)
        {
            return PeopleResult.Conflict(ReopenAdvancesPaid, new Dictionary<string, object?> { ["advances"] = paidOut });
        }

        // S1.62b (review S1.62 finding 1): a held salary of the run that a held_release run reserved or paid is paid by that run; recalculating it would leave the payment,
        // the hold and the release run's journal on a figure the run no longer has (the database refuses it too, ck_pay_run_released_hold).
        var released = await db.Set<SalaryHold>().AsNoTracking().Where(h => h.CompanyId == run.CompanyId && h.HeldFromRunId == run.Id && h.ReleaseRunId != null)
            .Select(h => h.Id).ToListAsync(ct).ConfigureAwait(false);
        if (released.Count > 0)
        {
            return PeopleResult.Conflict(ReopenReleased, new Dictionary<string, object?> { ["holdIds"] = released });
        }

        // S1.39b (review finding 9): a reversed result keeps its reversal; recalculating the run would book new figures over the reversal's negated ones.
        var reversed = await (from v in db.Set<PayResultReversal>().AsNoTracking()
                              join x in db.Set<PayResult>().AsNoTracking() on v.ResultId equals x.Id
                              where x.CompanyId == run.CompanyId && x.PayRunId == run.Id
                              select v.Id).CountAsync(ct).ConfigureAwait(false);
        return reversed > 0 ? PeopleResult.Conflict(ReopenReversed, new Dictionary<string, object?> { ["results"] = reversed }) : null;
    }

    // ================================================================== close (Build item 8)

    public async Task<PeopleResult> CloseAsync(Guid runId, CancellationToken cancellationToken)
    {
        var (probe, refusal) = await RunAsync(runId, PayRunPermissions.Close, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var journalRequired = await JournalRequiredAsync(probe!.CompanyId, cancellationToken).ConfigureAwait(false);
        var user = actor.UserId;
        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var run = await HoldAsync(runId, cancellationToken).ConfigureAwait(false);

        // G7 (R-3762): a run with nothing left to pay is paid. A reversal says so itself; a run that was stuck before, or that never had anything to pay, is told here.
        if (run.Status is "locked" or "posted" && !PayRunStages.Facts(run).Paid && await Payments.PaymentBatchService.NothingLeftAsync(db, run.Id, cancellationToken).ConfigureAwait(false))
        {
            await payStages.MarkPaidAsync(run.Id, user, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            await db.Entry(run).ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        var (paid, posted) = PayRunStages.Facts(run);
        if (run.Status is not ("paid" or "posted") || !PayCloseRules.Closable(paid, posted, journalRequired))
        {
            return PeopleResult.Conflict(NotClosable, new Dictionary<string, object?>
            {
                ["status"] = run.Status, ["paid"] = paid, ["posted"] = posted, ["journalRequired"] = journalRequired,
            });
        }

        // S1.39b: an off-cycle run closes by itself (nothing of its own left waiting); only the regular run closes the pay period.
        if (run.Kind != PayRunKinds.Regular)
        {
            var own = await db.Set<PayInput>().AsNoTracking().CountAsync(i => i.ForRunId == run.Id && i.Status == "pending", cancellationToken).ConfigureAwait(false);
            if (own > 0)
            {
                return PeopleResult.Conflict(PendingInputs, new Dictionary<string, object?> { ["pendingInputs"] = own });
            }

            run.Status = "closed";
            run.StageLog = PayCalculator.Stage(run.StageLog, "closed", now, user, new Dictionary<string, object?> { ["journalRequired"] = journalRequired });
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PayRunStageService.MirrorAsync(db, run, now, user, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
            {
                ["id"] = run.Id, ["status"] = run.Status, ["payPeriodId"] = run.PayPeriodId, ["periodStatus"] = null, ["openedPeriodId"] = null, ["rowVersion"] = run.RowVersion,
            });
        }

        // The regular run closes its pay period, which then takes nothing new (the database guard): every other run of the period must be finished first.
        var others = await db.Set<PayRun>().AsNoTracking()
            .Where(r => r.PayPeriodId == run.PayPeriodId && r.PayGroupId == run.PayGroupId && r.Id != run.Id && r.Status != "closed" && r.Status != "cancelled")
            .Select(r => r.RunNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (others.Count > 0)
        {
            return PeopleResult.Conflict(OtherRunsOpen, new Dictionary<string, object?> { ["runs"] = others });
        }

        // Nothing may be left waiting in the period it closes (review S1.38b finding 1): an input still pending (an excluded employee's, or one that came in after
        // the lock) is cancelled, moved to a later period or paid by an off-cycle run first; after the close the period takes and moves nothing.
        var waiting = await db.Set<PayInput>().AsNoTracking().CountAsync(i => i.PayPeriodId == run.PayPeriodId && i.Status == "pending", cancellationToken).ConfigureAwait(false);
        if (waiting > 0)
        {
            return PeopleResult.Conflict(PendingInputs, new Dictionary<string, object?> { ["pendingInputs"] = waiting });
        }

        // S1.39b (FR-XM-27): a reversed result of the period must be paid again by a correction run first (a closed period takes no new run).
        // G7 (R-3762): only a result that paid the month. A bonus gave its inputs back, and none of them waits any more (asked above): it was paid again by another run, or cancelled for good.
        var reversed = await (from v in db.Set<PayResultReversal>().AsNoTracking()
                                 join x in db.Set<PayResult>().AsNoTracking() on v.ResultId equals x.Id
                                 join xr in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals xr.Id
                                 join xe in db.Set<PayRunEmployee>().AsNoTracking() on new { x.PayRunId, x.EmploymentId } equals new { xe.PayRunId, xe.EmploymentId }
                                 where x.PayPeriodId == run.PayPeriodId
                                       && xr.Kind != PayRunKinds.EarlySalary // S1.82a (R-2103): the regular run paid the month
                                       && !db.Set<PayResult>().Any(c => c.CorrectsResultId == x.Id && db.Set<PayRun>().Any(cr => cr.Id == c.PayRunId && cr.Status == "closed"))
                                       && xr.Kind != PayRunKinds.Bonus
                                 select new { xr.Kind, xe.Snapshot }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var uncorrected = reversed.Count(r => r.Kind != PayRunKinds.Correction || !PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(r.Snapshot)).InputsOnly);
        if (uncorrected > 0)
        {
            return PeopleResult.Conflict(ReversalUncorrected, new Dictionary<string, object?> { ["reversals"] = uncorrected });
        }

        run.Status = "closed";
        run.StageLog = PayCalculator.Stage(run.StageLog, "closed", now, user, new Dictionary<string, object?> { ["journalRequired"] = journalRequired });
        EmploymentApplier.Bump(run, now, user);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PayRunStageService.MirrorAsync(db, run, now, user, cancellationToken).ConfigureAwait(false);

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_periods where id = {run.PayPeriodId} for update", cancellationToken).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().FirstAsync(p => p.Id == run.PayPeriodId, cancellationToken).ConfigureAwait(false);
        Guid? opened = null;
        if (period.Status != "closed")
        {
            period.Status = "closed";
            EmploymentApplier.Bump(period, now, user);
            var next = await db.Set<PayPeriod>().Where(p => p.PayGroupId == period.PayGroupId && p.StartDate > period.EndDate).OrderBy(p => p.StartDate)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (next is { Status: "future" })
            {
                next.Status = "open";
                EmploymentApplier.Bump(next, now, user);
                opened = next.Id;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>
        {
            ["id"] = run.Id,
            ["status"] = run.Status,
            ["payPeriodId"] = period.Id,
            ["periodStatus"] = period.Status,
            ["openedPeriodId"] = opened,
            ["rowVersion"] = run.RowVersion,
        });
    }

    // ================================================================== shared

    private async Task<bool> JournalRequiredAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmPayJournalRequired, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind != JsonValueKind.False; // on unless the company switched it off
    }

    /// <summary>The run (permission, then the caller's data scope); a refusal otherwise.</summary>
    private async Task<(PayRun? Run, PeopleResult? Refusal)> RunAsync(Guid runId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, permission, Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return (run, null); // S1.39b: every kind of run is locked, reopened and closed the same way (FR-HRM-PAY-15)
    }

    /// <summary>The run row held for this transaction.</summary>
    private async Task<PayRun> HoldAsync(Guid runId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", ct).ConfigureAwait(false);
        var tracked = db.ChangeTracker.Entries<PayRun>().FirstOrDefault(e => e.Entity.Id == runId);
        if (tracked is not null)
        {
            await tracked.ReloadAsync(ct).ConfigureAwait(false);
            return tracked.Entity;
        }

        return await db.Set<PayRun>().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("errors.data.not_found");
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A row of the lines' sums by component and allocation.</summary>
    private sealed record AllocatedSumRow(Guid ComponentId, string Allocation, decimal Amount);
}

/// <summary>A held reopen of a locked run: the run and its company (no amount; the reason is the request's).</summary>
internal sealed record PayRunReopenPlan(Guid RunId, Guid CompanyId);
