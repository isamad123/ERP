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

    /// <summary>The same answer as the person themself reads it: without the requests their type does not tell its subjects of (R-1751). The settlement and HR keep the whole answer.</summary>
    public static async Task<SeparationOpenItems> ForThePersonAsync(SeparationOpenItems open, HrmDbContext db, IWorkflowQueries approvals, CancellationToken ct)
    {
        if (await db.Set<Employment>().AsNoTracking().Where(e => e.Id == open.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) is not { } user)
        {
            return open;
        }

        var untold = (await approvals.OpenApprovalsOfAsync(user, null, ct).ConfigureAwait(false)).OpenRequests.Where(r => !r.Told).Select(r => r.InstanceId.ToString()).ToHashSet(StringComparer.Ordinal);
        var items = open.Items.Where(i => i.Source != ApprovalSource || !untold.Contains(i.Key)).ToList();
        return open with { Items = items, Complete = !items.Any(i => i.Blocking) };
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
            .Select(c => new SeparationOpenItem(Code, c.ClaimId.ToString(), "hrm.separation.open.expense_claim", null, c.ClaimNo, "/expenses", true))];
}

/// <summary>Open travel advances as an open-item source (slice S1.75d, FR-XM-29, R-2052): one item per trip with money still open; no amount is shown.</summary>
internal sealed class TravelAdvanceOpenItemSource(IOpenTravelAdvances advances) : ISeparationOpenItemSource
{
    public const string SourceCode = "travel_advances";

    public string Code => SourceCode;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken) =>
        [.. (await advances.OpenForAsync(employmentId, cancellationToken).ConfigureAwait(false))
            .Select(a => new SeparationOpenItem(Code, a.RequestId.ToString(), "hrm.separation.open.travel_advance", null, a.RequestNo, "/travel-requests", true))];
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
        // Review S1.43 finding 9: between a cancel and its redo, the assets of the cancelled settlement that were not written off (open, or recovered on it) are still owed.
        var live = await db.Set<FinalSettlement>().AsNoTracking().AnyAsync(s => s.EmploymentId == employmentId && s.Status != SettlementStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
        var cancelled = live ? null : await db.Set<FinalSettlement>().AsNoTracking().Where(s => s.EmploymentId == employmentId && s.Status == SettlementStatuses.Cancelled)
            .OrderByDescending(s => s.CancelledAt).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var rows = await (from i in db.Set<FinalSettlementItem>().AsNoTracking()
                          join s in db.Set<FinalSettlement>().AsNoTracking() on i.SettlementId equals s.Id
                          where s.EmploymentId == employmentId && i.Manual
                                && ((s.Status != SettlementStatuses.Cancelled && (i.Status == "open" || i.Status == "pending"))
                                    || (s.Id == cancelled && (i.Status == "open" || i.Resolution == SettlementStatuses.Recovered)))
                          orderby i.CreatedAt, i.Id
                          select new { i.ItemKey, i.TitleKey, i.Title }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new SeparationOpenItem(Code, r.ItemKey, r.TitleKey ?? "hrm.settlement.open.asset",
            r.Title?.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!), null, "/payroll/settlements", true))];
    }
}

/// <summary>
/// The leaver's handover tasks outside their own offboarding clearance items, as an open-item source (slice S1.43, review finding 11 of the S1.25b contract; FR-XM-29 "open tasks
/// requiring handover"): every pending checklist item the leaver owns or has claimed on any checklist that is not cancelled (another person's onboarding or offboarding, a team
/// member's item), except the clearance items of their own separation (listed by the clearance itself). Closed by handing it to a named person or written off with approval.
/// </summary>
internal sealed class TaskOpenItemSource(HrmDbContext db) : ISeparationOpenItemSource
{
    public const string SourceCode = "tasks";
    public const string TitleKey = "hrm.settlement.open.task";

    public string Code => SourceCode;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var user = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (user is not { } leaver)
        {
            return [];
        }

        var own = await db.Set<Separation>().AsNoTracking().Where(s => s.EmploymentId == employmentId).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = await (from i in db.Set<ChecklistItem>().AsNoTracking()
                          join c in db.Set<Checklist>().AsNoTracking() on i.ChecklistId equals c.Id
                          where i.OwnerUserId == leaver && i.Status == ChecklistStatuses.Pending && c.Status != ChecklistStatuses.Cancelled
                                && !(i.IsClearance && c.SeparationId != null && own.Contains(c.SeparationId.Value))
                          orderby i.DueDate, i.Id
                          select new { i.Id, i.TitleI18n, i.DueDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new SeparationOpenItem(SourceCode, r.Id.ToString(), TitleKey, ChecklistTemplateService.TextFrom(r.TitleI18n), null, "/me/tasks", true, r.DueDate))];
    }
}

/// <summary>
/// The leaver's open field tasks (S1.67a) as an open-item source (slice G6, line B26, R-3288; FR-XM-29, FR-HRM-TFA-23): a task they work on and nobody else does. It is closed at its place: the task is given to somebody
/// else, handed in or cancelled there, and the item is gone; the settlement itself can only write it off with approval, because giving a field task away is the assigner's right.
/// </summary>
internal sealed class FieldTaskOpenItemSource(HrmDbContext db) : ISeparationOpenItemSource
{
    public const string SourceCode = "field_tasks";

    public string Code => SourceCode;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var open = Tasks.TaskModel.Machine.Open.ToList();
        var assignees = db.Set<TaskAssignee>().AsNoTracking().Where(a => a.Active);
        var rows = await db.Set<WorkTask>().AsNoTracking()
            .Where(t => open.Contains(t.Status) && assignees.Any(a => a.TaskId == t.Id && a.EmploymentId == employmentId)
                && !assignees.Any(a => a.TaskId == t.Id && a.EmploymentId != employmentId && db.Set<Employment>().Any(e => e.Id == a.EmploymentId && e.Status != "separated" && e.Status != "cancelled")))
            .OrderBy(t => t.DueAt).ThenBy(t => t.Id).Select(t => new { t.Id, t.TaskNo, t.DueAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(t => new SeparationOpenItem(SourceCode, t.Id.ToString(), "hrm.separation.open.field_task", null, t.TaskNo, $"/tasks/{t.Id}", true, t.DueAt is { } due ? DateOnly.FromDateTime(due.UtcDateTime) : null))];
    }
}

/// <summary>
/// The leaver's open compliance tasks (S1.46a) as an open-item source (slice S1.43, review finding 11): a task they own that is not filed or not applicable. Closed by handing it
/// to a named person or written off with approval.
/// </summary>
internal sealed class ComplianceOpenItemSource(HrmDbContext db) : ISeparationOpenItemSource
{
    public const string SourceCode = "compliance";
    public const string TitleKey = "hrm.settlement.open.compliance";

    public string Code => SourceCode;

    public async Task<IReadOnlyList<SeparationOpenItem>> OpenItemsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var user = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (user is not { } leaver)
        {
            return [];
        }

        var rows = await db.Set<ComplianceTask>().AsNoTracking()
            .Where(t => t.OwnerUserId == leaver && (t.Status == "upcoming" || t.Status == "due" || t.Status == "overdue"))
            .OrderBy(t => t.DueDate).ThenBy(t => t.Id).Select(t => new { t.Id, t.PeriodLabel, t.DueDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new SeparationOpenItem(SourceCode, r.Id.ToString(), TitleKey, null, r.PeriodLabel, "/payroll/compliance", true, r.DueDate))];
    }
}
