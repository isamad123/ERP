using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>
/// The payroll input of approved expense claims (slice S1.42 Build item 5; FR-HRM-EXP-05, FR-HRM-PAY-07): the pending input of source
/// <c>expense_claim</c> that approval wrote for the period (and the one this run already used, so a second calculation of the run reads it again), as a
/// component amount of the claim's reimbursement component. A saved result marks the input <c>consumed</c> by the run. The claim stays approved with
/// payment status <c>pending</c> until the pay run that pays it answers through <see cref="IExpensePaymentReturn"/> (S1.38). The generic provider of
/// one-time inputs leaves this source to this provider.
/// </summary>
internal sealed class ExpenseInputProvider(HrmDbContext db, IClock clock, IServiceProvider services) : ClaimInputProvider(db, clock, services, ProviderCode, ExpenseEvents.PayInputSource)
{
    public const string ProviderCode = "expenses";
}

/// <summary>
/// The payroll inputs of approved claims of one source (<c>hrm.pay_inputs.source_type</c>): expense claims (S1.42) and, G8, benefit claims. Both are read, reserved and used in exactly the same way.
/// </summary>
internal abstract class ClaimInputProvider(HrmDbContext db, IClock clock, IServiceProvider services, string code, string sourceType) : IPayInputProvider
{
    /// <summary>The sources whose inputs belong to a claim: paid with their claim, never by the generic provider of one-time inputs.</summary>
    public static readonly string[] Sources = [ExpenseEvents.PayInputSource, BenefitClaimEvents.PayInputSource];

    /// <summary>
    /// The claims the results of a run pay, by employment and source: those whose input the run used, and, for a held salary that a <c>held_release</c> run pays, those whose input the held run used (R-3541). An
    /// employee whose result is still held in the run is paid nothing by it (review S1.62 finding 2), so the whole run (<paramref name="employmentIds"/> null) never speaks for them. Somebody named is asked about because a
    /// payment line of their own result says so: a held salary released with the next month's payroll is paid by its original result, whose person keeps the status held (re-check N1). Everything that tells a
    /// claim about a payment asks here.
    /// </summary>
    public static async Task<List<PaidClaim>> PaidByAsync(HrmDbContext db, Guid runId, IReadOnlyCollection<Guid>? employmentIds, CancellationToken ct)
    {
        var whole = employmentIds is null;
        var results = db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && (!whole || e.Status != "held")).Select(e => new { RunId = e.PayRunId, e.EmploymentId })
            .Concat(db.Set<SalaryHold>().AsNoTracking().Where(h => h.ReleaseRunId == runId).Select(h => new { RunId = h.HeldFromRunId, h.EmploymentId }));
        var rows = await (from r in results
                          join i in db.Set<PayInput>().AsNoTracking() on new { RunId = (Guid?)r.RunId, r.EmploymentId } equals new { RunId = i.ConsumedByRunId, i.EmploymentId }
                          where i.Status == "consumed" && Sources.Contains(i.SourceType) && i.SourceId != null && (employmentIds == null || employmentIds.Contains(i.EmploymentId))
                          select new { i.EmploymentId, i.SourceType, SourceId = i.SourceId!.Value }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderBy(r => r.SourceId).Select(r => new PaidClaim(r.EmploymentId, r.SourceType, r.SourceId))];
    }

    /// <summary>One claim a result pays.</summary>
    public sealed record PaidClaim(Guid EmploymentId, string SourceType, Guid Id);

    /// <summary>A claim that waits in a pay period for somebody its regular run leaves out.</summary>
    public sealed record LeftOut(string Source, string ClaimNo, string EmployeeNo);

    /// <summary>How many claims wait although the run leaves the person out, and those the caller may see.</summary>
    public sealed record LeftOutClaims(int Total, IReadOnlyList<LeftOut> Items);

    private const int LeftOutShown = 200;

    /// <summary>
    /// The claims that wait for the salary of a regular run's month although the run does not hold the person (left out, another pay group, gone): no run would pay them and the month could not be closed (R-3539).
    /// Numbers only, never an amount. A claim is named to whoever may read claims of that person (a benefit claim: <c>hrm.benefit_claims.read</c>); the others are only counted.
    /// </summary>
    public static async Task<LeftOutClaims> LeftOutAsync(HrmDbContext db, IDataScopeFilter scope, IScopeQuerySource source, PayRun run, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.Regular)
        {
            return new LeftOutClaims(0, []);
        }

        var rows = await (from i in db.Set<PayInput>().AsNoTracking()
                          join e in db.Set<Employment>().AsNoTracking() on i.EmploymentId equals e.Id
                          where i.PayPeriodId == run.PayPeriodId && i.Status == "pending" && i.ForRunId == null && Sources.Contains(i.SourceType) && i.SourceId != null
                                && !db.Set<PayRunEmployee>().Any(m => m.PayRunId == run.Id && m.EmploymentId == i.EmploymentId && m.Status != "excluded")
                          select new { i.SourceType, SourceId = i.SourceId!.Value, e.EmployeeNo }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Where(r => r.SourceType == ExpenseEvents.PayInputSource).Select(r => r.SourceId).ToList();
        var numbers = ids.Count == 0 ? [] : await (await scope.ApplyAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(c => ids.Contains(c.Id)), ExpenseClaimAccess.Scope, "read", source, ct).ConfigureAwait(false))
            .ToDictionaryAsync(c => c.Id, c => c.ClaimNo ?? string.Empty, ct).ConfigureAwait(false);
        ids = [.. rows.Where(r => r.SourceType == BenefitClaimEvents.PayInputSource).Select(r => r.SourceId)];
        if (ids.Count > 0)
        {
            var enrolments = await scope.ApplyActionAsync(db.Set<BenefitEnrollment>().AsNoTracking(), BenefitEnrollmentAccess.Scope, Contracts.Compensation.CompensationPermissions.ClaimsRead, source, ct).ConfigureAwait(false);
            foreach (var id in await (from c in db.Set<BenefitClaim>().AsNoTracking() join e in enrolments on c.EnrollmentId equals e.Id where ids.Contains(c.Id) select c.Id).ToListAsync(ct).ConfigureAwait(false))
            {
                numbers[id] = Application.Compensation.BenefitRules.ClaimNo(id);
            }
        }

        return new LeftOutClaims(rows.Count, [.. rows.Where(r => numbers.ContainsKey(r.SourceId)).Select(r => new LeftOut(r.SourceType, numbers[r.SourceId], r.EmployeeNo))
            .OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).ThenBy(r => r.ClaimNo, StringComparer.Ordinal).Take(LeftOutShown)]);
    }

    public string Code => code;

    /// <summary>
    /// Employees paid their period in full (S1.42) and, S1.62b, the employees of an <c>expense_payment</c> run, which take only the claim inputs reserved for them
    /// (<c>for_run_id</c>): a reserved input is never taken by the period's regular run, an unreserved one never by an expense payment run.
    /// </summary>
    public bool Serves(string runKind, bool full) => full || runKind == PayRunKinds.ExpensePayment;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ids = request.EmploymentIds.ToList();
        var period = db.Set<PayInput>().AsNoTracking().Where(i => i.SourceType == sourceType && ids.Contains(i.EmploymentId) && i.PayPeriodId == request.PayPeriodId);
        var pending = PayInputRowsProvider.Takeable(period.Where(i => i.Status == "pending"), request.PayRunId, request.Full);
        var cancelling = await PayInputsHeld.CancellingAsync(db, services, request.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var rows = await pending.Where(i => !cancelling.Contains(i.Id)).Concat(period.Where(i => i.Status == "consumed" && i.ConsumedByRunId == request.PayRunId))
            .OrderBy(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(i => new PayInputItem(i.EmploymentId, code, sourceType, i.Id, ComponentId: i.ComponentId, Amount: i.Amount, Units: i.Units))];
    }

    public async Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumed);
        var ids = consumed.Items.Where(c => c.Item.Provider == code && c.Item.SourceId is not null).Select(c => c.Item.SourceId!.Value).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        // The rows are taken for update: a cancel that came in after the batch read them makes the batch roll back and the employee is calculated again.
        var now = clock.UtcNow;
        var rows = await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = any({ids.ToArray()}) for update").ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count != ids.Count || rows.Any(r => !(r.Status == "pending" || (r.Status == "consumed" && r.ConsumedByRunId == consumed.PayRunId))))
        {
            throw new PayInputsChangedException();
        }

        foreach (var row in rows.Where(r => r.Status == "pending"))
        {
            row.Status = "consumed";
            row.ConsumedByRunId = consumed.PayRunId;
            EmploymentApplier.Bump(row, now, row.UpdatedBy); // the run records who calculated; the row keeps the person who made it
        }
    }
}

/// <summary>
/// The payment's answer to a claim (slice S1.42 Build item 5; FR-HRM-EXP-06): paid marks the approved claim <c>reimbursed</c> with the payment's reference;
/// failed keeps it approved with payment status <c>failed</c> so it can be paid again. A claim that is not approved, or that was already paid, is refused;
/// the same answer twice changes nothing. Called by the pay run that pays it (S1.38) and by the payment batch (S1.40a) in the transaction of the payment.
/// </summary>
internal sealed class ExpensePaymentReturnService(HrmDbContext db, IClock clock) : IExpensePaymentReturn
{
    public async Task<bool> RecordAsync(ExpensePaymentReturn answer, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (answer.Status is not ("paid" or "failed"))
        {
            return false;
        }

        if (transaction is not null && db.Database.CurrentTransaction is null)
        {
            db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
            await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        }

        var claim = await db.Set<ExpenseClaim>().FirstOrDefaultAsync(c => c.Id == answer.ClaimId, cancellationToken).ConfigureAwait(false);
        if (claim is null || claim.Status is not ("approved" or "reimbursed"))
        {
            return false;
        }

        if (claim.PaymentStatus == answer.Status && (answer.Status == "failed" || claim.Status == "reimbursed"))
        {
            return true; // the same answer again
        }

        if (claim.Status == "reimbursed")
        {
            return false; // paid already: a later failure answer does not undo it
        }

        claim.PaymentStatus = answer.Status;
        claim.PaymentReference = answer.Reference;
        claim.PaymentLineId = answer.PaymentLineId ?? claim.PaymentLineId; // S1.62b: the line of the expense payment run
        if (answer.Status == "paid")
        {
            claim.Status = "reimbursed";
            claim.ReimbursedAt = answer.At;
            // Part G12 (B136, R-3647): the person is told it was paid; no amount.
            var user = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == claim.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(clock.UtcNow), OccurredAt = clock.UtcNow, EventType = ExpenseEvents.ClaimReimbursed, AggregateType = ExpenseEvents.AggregateType, AggregateId = claim.Id,
                Payload = JsonSerializer.SerializeToDocument(new { claimId = claim.Id, claim_no = claim.ClaimNo, company_id = claim.CompanyId, userId = user, link = "/me/expenses" }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor = answer.By ?? claim.UpdatedBy }, JsonSerializerOptions.Web),
            });
        }

        EmploymentApplier.Bump(claim, clock.UtcNow, answer.By ?? claim.UpdatedBy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }
}

/// <summary>Claims of an employment that are not finished (FR-XM-29): drafts, and submitted or approved claims not yet paid. Amounts are not part of the answer (GHR-06).</summary>
internal sealed class ExpenseOpenClaimsReader(HrmDbContext db) : IExpenseOpenClaims
{
    public async Task<IReadOnlyList<OpenExpenseClaim>> OpenForAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var rows = await db.Set<ExpenseClaim>().AsNoTracking()
            .Where(c => c.EmploymentId == employmentId && (c.Status == "draft" || c.Status == "submitted" || (c.Status == "approved" && c.PaymentStatus != "paid")))
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.ClaimNo).Select(c => new { c.Id, c.ClaimNo, c.Status, c.PaymentStatus }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new OpenExpenseClaim(r.Id, r.ClaimNo, r.Status, r.PaymentStatus))];
    }
}
