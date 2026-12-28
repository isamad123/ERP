using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// Paid and posted (slice S1.38b Build item 8, ruling Q5; contract <see cref="IPayRunStages"/>): S1.40 reports that a finalized run is paid, S1.45 that its journal was
/// exported. Each move holds the run row, moves the status forward only (a posted run records its payment in the log and stays posted), appends the stage and keeps
/// the employees' copy of the status in step. Paid also answers the expense claims the run paid (S1.42, R-183). Registered in both hosts (no API-only service).
/// </summary>
internal sealed class PayRunStages(HrmDbContext db, IClock clock, IExpensePaymentReturn expenses) : IPayRunStages
{
    public const string NotFinalized = "errors.hrm.pay.run.not_finalized";

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    // ================================================================== paid and posted (Build item 8, contract IPayRunStages)

    public Task<PayRunStageAnswer> MarkPaidAsync(Guid payRunId, Guid by, DbTransaction? transaction, CancellationToken cancellationToken) =>
        OnTransactionAsync(transaction, async ct =>
        {
            var run = await HoldAsync(payRunId, ct).ConfigureAwait(false);
            if (run is null)
            {
                return new PayRunStageAnswer(false, "errors.data.not_found", null);
            }

            if (!Final.Contains(run.Status) || run.Status == "closed")
            {
                return new PayRunStageAnswer(false, NotFinalized, run.Status);
            }

            if (Facts(run).Paid)
            {
                return new PayRunStageAnswer(false, null, run.Status); // the same answer again
            }

            var now = clock.UtcNow;
            var user = by;
            run.Status = PayCloseRules.AfterPaid(run.Status);
            run.StageLog = PayCalculator.Stage(run.StageLog, PayCloseRules.Paid, now, user);
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await PayRunStageService.MirrorAsync(db, run, now, user, ct).ConfigureAwait(false);

            // S1.42 (R-183): the expense claims whose payroll input this run paid are reimbursed (the claim is the input's source). S1.62b (review S1.62 finding 2): never
            // a held employee's (their result is not paid until the release; the release's own payment answers them).
            var claims = await (from i in db.Set<PayInput>().AsNoTracking()
                                join e in db.Set<PayRunEmployee>().AsNoTracking() on new { RunId = run.Id, i.EmploymentId } equals new { RunId = e.PayRunId, e.EmploymentId }
                                where i.ConsumedByRunId == run.Id && i.Status == "consumed" && Expenses.ClaimInputProvider.Sources.Contains(i.SourceType) && i.SourceId != null && e.Status != "held"
                                select new { i.SourceType, Id = i.SourceId!.Value }).Distinct().ToListAsync(ct).ConfigureAwait(false);
            var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            foreach (var claim in claims.OrderBy(c => c.Id))
            {
                if (claim.SourceType == ExpenseEvents.PayInputSource)
                {
                    await expenses.RecordAsync(new ExpensePaymentReturn(claim.Id, "paid", run.RunNo, now, user), tx, ct).ConfigureAwait(false);
                }
                else
                {
                    await Compensation.BenefitClaimPayments.AnswerAsync(db, claim.Id, "paid", run.RunNo, null, now, user, ct).ConfigureAwait(false); // G8
                }
            }

            // S1.43 (FR-XM-05): the settlements a final-settlement run paid are paid and final from now on.
            await Settlements.SettlementLocking.PaidAsync(db, run, now, user, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PayRunStageAnswer(true, null, run.Status);
        }, cancellationToken);

    public Task<PayRunStageAnswer> MarkPostedAsync(Guid payRunId, Guid exportId, Guid by, DbTransaction? transaction, CancellationToken cancellationToken) =>
        OnTransactionAsync(transaction, async ct =>
        {
            var run = await HoldAsync(payRunId, ct).ConfigureAwait(false);
            if (run is null)
            {
                return new PayRunStageAnswer(false, "errors.data.not_found", null);
            }

            if (!Final.Contains(run.Status) || run.Status == "closed")
            {
                return new PayRunStageAnswer(false, NotFinalized, run.Status);
            }

            if (Facts(run).Posted)
            {
                return new PayRunStageAnswer(false, null, run.Status); // posted already (a later export of the same run changes nothing here)
            }

            var now = clock.UtcNow;
            var user = by;
            run.Status = PayCloseRules.AfterPosted(run.Status);
            run.StageLog = PayCalculator.Stage(run.StageLog, PayCloseRules.Posted, now, user, new Dictionary<string, object?> { ["exportId"] = exportId });
            EmploymentApplier.Bump(run, now, user);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await PayRunStageService.MirrorAsync(db, run, now, user, ct).ConfigureAwait(false);
            return new PayRunStageAnswer(true, null, run.Status);
        }, cancellationToken);

    /// <summary>Runs the move in the caller's transaction (this context joins it) or in a transaction of its own.</summary>
    private async Task<PayRunStageAnswer> OnTransactionAsync(DbTransaction? transaction, Func<CancellationToken, Task<PayRunStageAnswer>> move, CancellationToken ct)
    {
        if (transaction is not null && db.Database.CurrentTransaction is null)
        {
            db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        }

        if (db.Database.CurrentTransaction is not null)
        {
            // The move runs in the caller's transaction or not at all (review S1.38b finding 6): a context already in another transaction is refused.
            if (transaction is not null && db.Database.CurrentTransaction.GetDbTransaction() != transaction)
            {
                throw new InvalidOperationException("The pay run stage must run in the caller's transaction, but this scope's HR context is in another one.");
            }

            return await move(ct).ConfigureAwait(false);
        }

        await using var own = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var answer = await move(ct).ConfigureAwait(false);
        if (answer.Changed)
        {
            await own.CommitAsync(ct).ConfigureAwait(false);
        }

        return answer;
    }

    /// <summary>Whether the run's stage log records its payment and its posting.</summary>
    public static (bool Paid, bool Posted) Facts(PayRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var stages = PayCalculator.Entries(run.StageLog).Select(e => e["stage"]?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        return (stages.Contains(PayCloseRules.Paid), stages.Contains(PayCloseRules.Posted));
    }

    private async Task<PayRun?> HoldAsync(Guid runId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {runId} for update", ct).ConfigureAwait(false);
        var tracked = db.ChangeTracker.Entries<PayRun>().FirstOrDefault(e => e.Entity.Id == runId);
        if (tracked is not null)
        {
            await tracked.ReloadAsync(ct).ConfigureAwait(false);
            return tracked.Entity;
        }

        return await db.Set<PayRun>().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
    }
}
