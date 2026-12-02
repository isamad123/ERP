using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The clearance contract (slice S1.25b Build item 9; FR-HRM-ONB-04, FR-XM-29): what is still open for a leaver. Clearance items of the offboarding checklist still pending, the person's open
/// approval tasks and requests (the kernel's <c>IWorkflowQueries</c>; a separation's own request is not counted against it) and what every registered <see cref="ISeparationOpenItemSource"/>
/// reports. It answers in-process and takes no permission; the caller shows it only to people who may see it. S1.43 refuses a final settlement while <see cref="SeparationOpenItems.Complete"/> is false.
/// </summary>
internal sealed class SeparationClearance(HrmDbContext db, IWorkflowQueries approvals, IEnumerable<ISeparationOpenItemSource> sources) : ISeparationClearance
{
    public const string ClearanceSource = "clearance";
    public const string ApprovalSource = "approval";
    public const string TaskTitleKey = "hrm.separation.open.approval_task";
    public const string RequestTitleKey = "hrm.separation.open.approval_request";
    public const string ClearanceTitleKey = "hrm.separation.open.clearance_item";

    public async Task<SeparationOpenItems> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return new SeparationOpenItems(employmentId, null, null, [], true);
        }

        var separation = await db.Set<Separation>().AsNoTracking()
            .Where(s => s.EmploymentId == employmentId && (s.Status == SeparationStatuses.Submitted || s.Status == SeparationStatuses.Accepted || s.Status == SeparationStatuses.Completed))
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<SeparationOpenItem>();

        if (separation is not null)
        {
            var pending = await db.Set<ChecklistItem>().AsNoTracking()
                .Where(i => i.IsClearance && i.Status == ChecklistStatuses.Pending && db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.SeparationId == separation.Id && c.Status != ChecklistStatuses.Cancelled))
                .OrderBy(i => i.Seq).ThenBy(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            items.AddRange(pending.Select(i => new SeparationOpenItem(
                ClearanceSource, i.Id.ToString(), ClearanceTitleKey, ChecklistTemplateService.TextFrom(i.TitleI18n), i.OwnerKind, "/me/tasks", true, i.DueDate)));
        }

        if (employment.UserRef is { } user)
        {
            var open = await approvals.OpenApprovalsOfAsync(user, null, cancellationToken).ConfigureAwait(false);
            items.AddRange(open.TasksToDecide.Select(t => new SeparationOpenItem(ApprovalSource, t.TaskId.ToString(), TaskTitleKey, null, t.DocumentType, "/approvals", true, t.DueAt is { } due ? DateOnly.FromDateTime(due.UtcDateTime) : null)));
            items.AddRange(open.OpenRequests
                .Where(r => !(r.DocumentType == SeparationEvents.DocumentType && separation is not null && r.DocumentId == separation.Id))
                // S1.43 (review of this contract): the final settlement's own approval and its write-offs are about the leaver but are the settlement's process, not open items of theirs.
                .Where(r => r.DocumentType is not (SettlementEvents.DocumentType or SettlementEvents.WriteOffDocumentType))
                .Select(r => new SeparationOpenItem(ApprovalSource, r.InstanceId.ToString(), RequestTitleKey, null, r.DocumentType, "/approvals", true)));
        }

        foreach (var source in sources.OrderBy(s => s.Code, StringComparer.Ordinal))
        {
            items.AddRange(await source.OpenItemsAsync(employmentId, cancellationToken).ConfigureAwait(false));
        }

        return new SeparationOpenItems(employmentId, separation?.Id, separation?.LastWorkingDay, items, !items.Any(i => i.Blocking));
    }
}

/// <summary>Loans and advances as an open-item source (S1.41 offered <c>IOutstandingLoans</c> for clearance): one item per loan with something left to repay; no amount is shown.</summary>
internal sealed class LoanOpenItemSource(IOutstandingLoans loans) : ISeparationOpenItemSource
{
    public string Code => "loans";

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken) =>
        [.. (await loans.ForAsync([employmentId], cancellationToken).ConfigureAwait(false))
            .Select(l => new SeparationOpenItem(Code, l.LoanId.ToString(), "hrm.separation.open.loan", null, l.LoanNo, "/payroll/loans", true, l.NextDue))];
}

/// <summary>Expense claims as an open-item source (S1.42 offered <c>IExpenseOpenClaims</c> for clearance): one item per claim not yet paid; no amount is shown.</summary>
internal sealed class ExpenseOpenItemSource(IExpenseOpenClaims claims) : ISeparationOpenItemSource
{
    public string Code => "expenses";

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken) =>
        [.. (await claims.OpenForAsync(employmentId, cancellationToken).ConfigureAwait(false))
            .Select(c => new SeparationOpenItem(Code, c.ClaimId.ToString(), "hrm.separation.open.expense_claim", null, c.ClaimNo, "/me/expenses", true))];
}

/// <summary>
/// Unreturned assets as an open-item source (slice S1.43, ruling Q4; FR-XM-29): the assets HR recorded on the leaver's settlement (not cancelled) that are not yet resolved. No
/// asset module exists in 1.0; this source answers for it until the asset module of release 1.1 registers its own. No amount is shown.
/// </summary>
internal sealed class AssetOpenItemSource(HrmDbContext db) : ISeparationOpenItemSource
{
    public string Code => "assets";

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var rows = await (from i in db.Set<FinalSettlementItem>().AsNoTracking()
                          join s in db.Set<FinalSettlement>().AsNoTracking() on i.SettlementId equals s.Id
                          where s.EmploymentId == employmentId && s.Status != SettlementStatuses.Cancelled && i.Manual && (i.Status == "open" || i.Status == "pending")
                          orderby i.CreatedAt, i.Id
                          select new { i.ItemKey, i.TitleKey, i.Title }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new SeparationOpenItem(Code, r.ItemKey, r.TitleKey ?? "hrm.settlement.open.asset",
            r.Title?.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!), null, "/payroll/settlements", true))];
    }
}
