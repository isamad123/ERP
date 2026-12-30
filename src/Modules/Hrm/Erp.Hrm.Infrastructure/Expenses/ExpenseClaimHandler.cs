using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>An HR context on the deciding connection and transaction, so the claim rows commit (or roll back) with the decision.</summary>
internal static class ExpenseOnTransaction
{
    public static async Task<HrmDbContext> OpenAsync(IServiceProvider services, DbTransaction transaction, CancellationToken ct)
    {
        var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        return db;
    }
}

/// <summary>
/// The end of the approval of an expense claim (document type <c>hrm.expense_claim</c>, slice S1.42 Build items 4 to 6; FR-HRM-EXP-03, EXP-05, EXP-06,
/// FR-XM-32: the kernel never lets the requester or the employee decide), on the deciding transaction. Approved: each line is accepted as the approvers
/// decided it (a line nobody changed is accepted in full), the approved total is kept, and the claim is paid the way it chose: through payroll, one payroll
/// input of the approved total for the first open pay period of the employee's pay group (the payroll provider reads it and marks it consumed), or by a
/// payment batch (payment status pending until S1.40a returns it). The event <c>hrm.expense_claim.approved</c> goes to the outbox with the totals by
/// category and coding (D-43: no Finance tables). A claim whose lines were all rejected ends rejected. Rejected: rejected. Returned: back to draft, with
/// the decisions cleared. Withdrawn or cancelled by an administrator: cancelled. A refusal is a <see cref="WorkflowException"/>, so the decision is
/// rolled back and the approver sees why.
/// </summary>
internal sealed class ExpenseClaimHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public const string NoPayGroup = "errors.hrm.expense.no_pay_group";
    public const string NoOpenPeriod = "errors.hrm.expense.no_open_period";
    public const string CurrencyMismatch = "errors.hrm.expense.currency_mismatch";
    public const string ComponentGone = "errors.hrm.expense.component_gone";

    public string DocumentType => ExpenseEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await ExpenseSettlement.LockAsync(db, outcome.CompanyId, cancellationToken).ConfigureAwait(false);
        // The row is held: a card match of one of its lines is before or after the decision, never beside it (review S1.75d L2).
        var id = outcome.DocumentId;
        var claim = (await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = {id} for update").ToListAsync(cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(x => x.CompanyId == outcome.CompanyId)
            ?? throw new WorkflowException("errors.hrm.expense.not_found");
        if (!ReturnedRequests.GoesOn(outcome, claim.Status == "submitted", claim.Status == "draft" && claim.WorkflowInstanceId == outcome.InstanceId, "errors.hrm.expense.not_waiting"))
        {
            return;
        }

        var now = clock.UtcNow;
        var lines = await db.Set<ExpenseClaimLine>().Where(l => l.ClaimId == claim.Id).OrderBy(l => l.ExpenseDate).ThenBy(l => l.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                await ApproveAsync(db, claim, lines, outcome, now, transaction, cancellationToken).ConfigureAwait(false);
                break;
            case WorkflowOutcomes.Returned:
                claim.Status = "draft";
                await ExpenseSettlement.ReleaseMatchesAsync(db, lines, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                foreach (var l in lines)
                {
                    l.ApprovedAmount = null;
                    l.DecisionReason = null;
                    l.DecidedBy = null;
                    l.DecidedAt = null;
                    EmploymentApplier.Bump(l, now, actor.UserId);
                }

                break;
            case WorkflowOutcomes.Rejected:
                claim.Status = "rejected";
                claim.ApprovedTotal = 0m;
                await ExpenseSettlement.ReleaseMatchesAsync(db, lines, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                break;
            default:
                claim.Status = "cancelled";
                await ExpenseSettlement.ReleaseMatchesAsync(db, lines, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                break;
        }

        EmploymentApplier.Bump(claim, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ApproveAsync(HrmDbContext db, ExpenseClaim claim, List<ExpenseClaimLine> lines, WorkflowOutcome outcome, DateTimeOffset now, DbTransaction transaction, CancellationToken ct)
    {
        foreach (var l in lines.Where(l => l.ApprovedAmount is null))
        {
            l.ApprovedAmount = l.Amount; // the approvers recorded only the lines they changed
            l.DecidedBy = outcome.DecidedBy;
            l.DecidedAt = now;
        }

        foreach (var l in lines)
        {
            EmploymentApplier.Bump(l, now, actor.UserId);
        }

        var total = lines.Sum(l => l.ApprovedAmount ?? 0m);
        claim.ApprovedTotal = total;
        if (total <= 0m)
        {
            claim.Status = "rejected"; // every line was rejected: nothing to pay and nothing for Finance
            await ExpenseSettlement.ReleaseMatchesAsync(db, lines, now, actor.UserId, ct).ConfigureAwait(false);
            return;
        }

        // S1.75d (R-2058): what the company paid to the card issuer and the trip's advance come off what the claim pays.
        var today = await new EmploymentApplier(db, services.GetRequiredService<Erp.Kernel.Contracts.Settings.ISettings>(), Policies.PolicyResolver.For(db, services)).TodayAsync(claim.CompanyId, now, ct).ConfigureAwait(false);
        var companyPaid = lines.Where(l => l.CompanyPaid).Sum(l => l.ApprovedAmount ?? 0m);
        var advance = await ExpenseSettlement.ApplyAdvanceAsync(db, claim, total, companyPaid, today, now, actor.UserId, ct).ConfigureAwait(false);
        claim.CompanyPaidTotal = companyPaid;
        claim.AdvanceAppliedTotal = advance;
        var payable = ClaimPayableRules.Payable(total, companyPaid, advance);
        claim.Status = "approved";
        claim.PaymentStatus = "pending";
        if (payable == 0m)
        {
            ExpenseSettlement.Finish(claim, now);
        }
        else if (claim.ReimburseVia == ExpenseReimbursement.Payroll && await ExpensePayrollInputs.WriteNextAsync(db, claim, payable, today, now, actor.UserId, ct).ConfigureAwait(false) is { } problem)
        {
            throw new WorkflowException(problem);
        }

        if (companyPaid > 0m)
        {
            db.Add(ExpenseSettlement.CompanyPaidEvent(claim, companyPaid, null, today, now, actor.UserId));
        }

        var categories = await db.Set<ExpenseCategory>().AsNoTracking().Where(c => lines.Select(l => l.CategoryId).Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var byCategory = lines.GroupBy(l => l.CategoryId).Select(g => new
        {
            categoryId = g.Key,
            categoryCode = categories[g.Key].Code,
            taxTreatment = categories[g.Key].TaxTreatment,
            amount = g.Sum(l => l.ApprovedAmount ?? 0m),
        }).OrderBy(x => x.categoryCode, StringComparer.Ordinal).ToList();
        var byCoding = lines.Where(l => (l.ApprovedAmount ?? 0m) > 0m).GroupBy(l => (Project: CodingOf(l, "project"), CostCentre: CodingOf(l, "costCentre")))
            .Select(g => new { project = g.Key.Project, costCentre = g.Key.CostCentre, amount = g.Sum(l => l.ApprovedAmount ?? 0m) })
            .OrderBy(x => x.project, StringComparer.Ordinal).ThenBy(x => x.costCentre, StringComparer.Ordinal).ToList();
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = ExpenseEvents.ClaimApproved,
            AggregateType = ExpenseEvents.AggregateType,
            AggregateId = claim.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["claimId"] = claim.Id,
                ["claimNo"] = claim.ClaimNo,
                ["companyId"] = claim.CompanyId,
                ["branchId"] = claim.BranchId,
                ["employmentId"] = claim.EmploymentId,
                ["currencyCode"] = claim.CurrencyCode,
                ["claimedTotal"] = claim.TotalAmount,
                ["approvedTotal"] = total,
                ["companyPaidTotal"] = companyPaid,
                ["advanceAppliedTotal"] = advance,
                ["reimburseVia"] = claim.ReimburseVia,
                ["byCategory"] = byCategory,
                ["byCoding"] = byCoding,
                ["approvedBy"] = outcome.DecidedBy,
                ["approvedAt"] = now,
                ["claim_no"] = claim.ClaimNo,
                ["company_id"] = claim.CompanyId,
                ["link"] = "/payroll/off-cycle",
            }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
        });
    }

    private static string? CodingOf(ExpenseClaimLine l, string name) =>
        l.CostAllocation.RootElement.ValueKind == JsonValueKind.Object && l.CostAllocation.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Receipt files of an expense claim (slice S1.42 Build item 2; FR-HRM-EXP-02, FR-KRN-DOC-01; owner type <c>hrm.expense_claims</c>, CR-114). The files
/// follow the claim: the person it is for and the person who made it, the people with an open approval task of it, and readers of claims whose data scope
/// covers it may read; the parties and the people who may make claims for this person (data scope) may add or delete while the claim is a draft; a receipt
/// marked sensitive is for the same people, of the readers only those whose role shows personal fields of a claim (S1.84a, R-2280; an ordinary receipt is a paper of the
/// company's spending, which an auditor checks). Nobody else, and nothing in another company's scope.
/// </summary>
internal sealed class ExpenseClaimAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IWorkflowQueries approvals, IFieldAccess fields) : IAttachmentOwner, ISensitiveFilesOwner, IOwnFileChangesOwner
{
    public string OwnerType => ExpenseEvents.OwnerType;

    /// <summary>A proof may show an illness or a family matter, and nobody marks one when uploading: every one is sensitive (S1.84b, R-2295).</summary>
    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var claim = await db.Set<ExpenseClaim>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (claim is null)
        {
            return null;
        }

        var source = new Erp.BuildingBlocks.Infrastructure.Persistence.DbContextScopeSource(db);
        var reader = await permissions.HasPermissionAsync(ExpensePermissions.Read, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(claim, Erp.Hrm.Application.Generated.ExpenseClaimAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var maker = await permissions.HasPermissionAsync(ExpensePermissions.Create, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(claim, Erp.Hrm.Application.Generated.ExpenseClaimAccess.Scope, "create", source, cancellationToken).ConfigureAwait(false);
        var party = await RequestFiles.IsPersonAsync(db, actor.UserId, claim.EmploymentId, cancellationToken).ConfigureAwait(false)
            || RequestFiles.IsMaker(actor.UserId, claim.CreatedBy, claim.Status is "draft" or "submitted", maker); // R-3354
        var approver = !party && claim.CreatedBy != actor.UserId && await ExpenseApprovers.IsApproverAsync(claim, actor.UserId, scope, approvals, source, cancellationToken).ConfigureAwait(false);
        var sensitive = party || approver || maker
            || (reader && await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.ExpenseClaims, Erp.Hrm.Application.Generated.ExpenseClaimAccess.Scope, "read", claim, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(claim.CompanyId, party || reader || approver, (party || maker) && claim.Status == "draft", sensitive);
    }
}

/// <summary>
/// Who may decide a claim that waits for a decision (slice S1.42; FR-HRM-EXP-03, GHR-06): the person its approval task is assigned to, or anyone who holds the
/// right to decide claims and whose data scope covers the claim (a manager for the team, HR and finance for the company; a role-queue step has no assigned
/// person until someone claims it). Never the person the claim is for or who made it (the caller checks), and never a claim that is not waiting.
/// </summary>
internal static class ExpenseApprovers
{
    public static async Task<bool> IsApproverAsync(ExpenseClaim claim, Guid userId, IDataScopeFilter scope, IWorkflowQueries approvals, IScopeQuerySource source, CancellationToken ct)
    {
        if (claim.Status != "submitted")
        {
            return false;
        }

        if ((await approvals.OpenApprovalsOfAsync(userId, null, ct).ConfigureAwait(false)).TasksToDecide.Any(t => t.DocumentId == claim.Id && t.DocumentType == ExpenseEvents.DocumentType))
        {
            return true;
        }

        return await scope.AllowsActionAsync(claim, Erp.Hrm.Application.Generated.ExpenseClaimAccess.Scope, ExpensePermissions.Decide, source, ct).ConfigureAwait(false);
    }
}
