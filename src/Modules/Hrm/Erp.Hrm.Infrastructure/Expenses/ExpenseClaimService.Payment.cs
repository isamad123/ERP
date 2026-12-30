using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// Another way of payment for an approved claim whose salary does not come (X3, R-3355; FR-HRM-EXP-05, EXP-06), as a benefit claim has it: the claim goes to the next open month of the person's pay group,
/// or waits for a payment run. The waiting payroll input is held and cancelled, never edited, and what the claim still pays is worked out by <see cref="ClaimPayableRules"/>. An input a run has used
/// stays: that run pays the claim. Asked with the right to make payment runs for claims; nobody moves a claim of their own.
/// </summary>
internal sealed partial class ExpenseClaimService
{
    public const string OwnClaim = "errors.hrm.expense.own_claim";
    public const string NotWaitingForSalary = "errors.hrm.expense.not_waiting_for_salary";
    public const string InARun = "errors.hrm.expense.in_a_run";
    public const string LeftBeforeNext = "errors.hrm.expense.left_before_next_salary";
    public const string MoveBusy = "errors.hrm.expense.move_busy";

    /// <summary>Whether the caller may give this claim another way of payment.</summary>
    private async Task<bool> MayMoveAsync(ExpenseClaim claim, CancellationToken ct) =>
        await scope.AllowsAsync(claim, ExpenseClaimAccess.Scope, "read", Source, ct).ConfigureAwait(false)
        && await scope.AllowsActionAsync(claim, ExpenseClaimAccess.Scope, OffCyclePermissions.ExpensePaymentCreate, Source, ct).ConfigureAwait(false);

    public async Task<PeopleResult> MovePaymentAsync(Guid claimId, ExpenseClaimMove input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(OffCyclePermissions.ExpensePaymentCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ExpenseClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayMoveAsync(peek, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if ((await OwnEmployment.IdsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false)).Contains(peek.EmploymentId))
        {
            return PeopleResult.Forbidden(OwnClaim);
        }

        var reason = input.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.Way is null || !ExpenseClaimMove.Ways.Contains(input.Way))
        {
            errors["way"] = [input.Way is null ? ExpenseRules.Required : ExpenseRules.ReimburseViaInvalid];
        }

        if (string.IsNullOrEmpty(reason) || reason.Length > ExpenseClaimMove.MaxReason)
        {
            errors["reason"] = [string.IsNullOrEmpty(reason) ? ExpenseRules.Required : TravelRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            return await InTransactionAsync(peek.EmploymentId, () => MoveAsync(claimId, input.Way!, reason!, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex as PostgresException ?? ex.InnerException as PostgresException) is { SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure })
        {
            db.ChangeTracker.Clear(); // payroll is working out the salary that would have taken the claim; nothing was changed
            return PeopleResult.Conflict(MoveBusy);
        }
    }

    private async Task<PeopleResult> MoveAsync(Guid claimId, string way, string reason, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var company = await db.Set<ExpenseClaim>().AsNoTracking().Where(c => c.Id == claimId).Select(c => c.CompanyId).FirstAsync(ct).ConfigureAwait(false);
        await ExpenseSettlement.LockAsync(db, company, ct).ConfigureAwait(false); // as every change of what a claim pays
        var claim = (await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = {claimId} for update").ToListAsync(ct).ConfigureAwait(false)).Single();
        if (claim.Status != "approved" || claim.ReimburseVia != ExpenseReimbursement.Payroll)
        {
            return PeopleResult.Conflict(NotWaitingForSalary);
        }

        var inputId = claim.PayInputId;
        var input = (await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = {inputId} for update").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
        if (claim.PaymentStatus != "pending" || claim.PaymentLineId is not null || input is not { Status: "pending" })
        {
            return PeopleResult.Conflict(InARun, new Dictionary<string, object?> { ["runId"] = input?.ConsumedByRunId });
        }

        PayInput? next = null;
        if (way == ExpenseClaimMove.NextSalary)
        {
            var today = await applier.TodayAsync(claim.CompanyId, now, ct).ConfigureAwait(false);
            var (period, problem) = await ExpensePayrollInputs.NextPeriodAsync(db, claim.EmploymentId, claim.CurrencyCode, today, ct, after: await ExpensePayrollInputs.StartOfAsync(db, input.PayPeriodId, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (period is not { } periodId)
            {
                return PeopleResult.Conflict(problem!);
            }

            var start = await ExpensePayrollInputs.StartOfAsync(db, periodId, ct).ConfigureAwait(false);
            if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == claim.EmploymentId && (e.SeparationDate < start
                    || db.Set<Separation>().Any(s => s.EmploymentId == e.Id && (s.Status == "accepted" || s.Status == "completed") && s.LastWorkingDay < start)), ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(LeftBeforeNext); // the next salary would never come either
            }

            next = ExpensePayrollInputs.New(claim, input.ComponentId, periodId, ClaimPayableRules.Payable(claim.ApprovedTotal ?? 0m, claim.CompanyPaidTotal, claim.AdvanceAppliedTotal), null, now, actor.UserId);
        }

        input.Status = "cancelled";
        EmploymentApplier.Bump(input, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the cancelled one first: one live input per claim and component
        if (next is not null)
        {
            db.Add(next);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        claim.ReimburseVia = next is null ? ExpenseReimbursement.PaymentBatch : ExpenseReimbursement.Payroll;
        claim.PayInputId = next?.Id;
        claim.PayPeriodId = next?.PayPeriodId;
        claim.PaymentMovedAt = now;
        claim.PaymentMovedBy = actor.UserId;
        claim.PaymentMoveReason = reason;
        EmploymentApplier.Bump(claim, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(claim, ct).ConfigureAwait(false));
    }
}
