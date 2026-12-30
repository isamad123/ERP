using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The leaver's own exit for the phone (slice S1.71c, <see cref="IMyExitService"/>). The person is always the token's user. The notice is the S1.25b calculation (the <c>notice_period</c> policy
/// and <see cref="SeparationRules"/>), the open things are the clearance contract's, reduced to counts, and the interview is the leaver's own form, survey and check-in items of the
/// offboarding checklist.
/// </summary>
internal sealed class MyExitService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IPolicyResolver policies,
    ISeparationClearance clearance,
    EmploymentApplier applier) : IMyExitService
{
    private static readonly string[] Current = ["active", "on_notice"];
    private static readonly string[] InterviewKinds = [ChecklistActionKinds.Form, ChecklistActionKinds.Survey, ChecklistActionKinds.CheckIn];

    public async Task<PeopleResult> SummaryAsync(DateOnly? lastDay, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(SeparationPermissions.Submit, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var users = await OwnRows.SignInsOfAsync(db, actor.UserId, ct).ConfigureAwait(false);
        var own = await OwnRows.OfPerson(db, actor.UserId).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).ToListAsync(ct).ConfigureAwait(false);
        var ids = own.Select(e => e.Id).ToList();
        var separation = (await db.Set<Separation>().AsNoTracking().Where(s => ids.Contains(s.EmploymentId)).ToListAsync(ct).ConfigureAwait(false))
            .Where(s => MyExitRules.Shown(MyExitRules.SentByPerson(s.Kind, s.CreatedBy, users), s.Status))
            .OrderBy(s => SeparationRules.IsOpen(s.Status) ? 0 : 1).ThenByDescending(s => s.CreatedAt).ThenBy(s => s.Id).FirstOrDefault();
        var working = own.FirstOrDefault(e => Current.Contains(e.Status)); // the employment a resignation without an id is for (S1.25b)
        var mayResign = working is { Status: "active" } && !(separation is not null && separation.EmploymentId == working.Id && SeparationRules.IsOpen(separation.Status));
        var live = separation is not null && separation.Status is SeparationStatuses.Accepted or SeparationStatuses.Completed;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            mayResign,
            notice = mayResign ? await NoticeAsync(working!, lastDay, ct).ConfigureAwait(false) : null,
            separation = separation is null ? null : new
            {
                id = separation.Id, kind = separation.Kind, status = separation.Status, submittedOn = separation.SubmittedOn, noticeDays = separation.NoticePeriodDays,
                requestedLastDay = separation.RequestedLastDay, lastWorkingDay = separation.LastWorkingDay, shortfallDays = separation.NoticeShortfallDays,
                // Withdrawn through the request itself while it waits; an accepted one only HR takes back (S1.25b Q10).
                withdrawInstanceId = separation.Kind == SeparationStatuses.Resignation && separation.Status == SeparationStatuses.Submitted ? separation.WorkflowInstanceId : null,
            },
            interview = live ? await InterviewAsync(separation!, ct).ConfigureAwait(false) : [],
            checklist = live ? await ProgressAsync(separation!, ct).ConfigureAwait(false) : null,
            open = live
                ? MyExitRules.Counts((await clearance.OpenItemsAsync(separation!.EmploymentId, ct).ConfigureAwait(false)).Items, SeparationClearance.ApprovalSource, SeparationClearance.RequestTitleKey)
                    .Select(c => new { source = c.Key, count = c.Value }).ToList()
                : [],
            settlement = live ? await SettlementAsync(separation!.EmploymentId, ct).ConfigureAwait(false) : null,
        });
    }

    /// <summary>What handing in the resignation today would mean; null days when no notice policy applies (the person then names the last day).</summary>
    private async Task<object> NoticeAsync(Employment employment, DateOnly? lastDay, CancellationToken ct)
    {
        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var resolution = await policies.ResolveAsync(employment.Id, SeparationRules.NoticePolicyType, today, ct).ConfigureAwait(false);
        var days = SeparationRules.NoticeDays(SeparationRules.FirstMatch(resolution), SeparationRules.ServiceMonths(employment.ServiceStartDate, today));
        var asked = lastDay >= today ? lastDay : null;
        var plan = days is null && asked is null ? null : SeparationRules.Plan(today, days ?? 0, asked);
        return new { today, days, lastWorkingDay = plan?.LastWorkingDay, shortfallDays = days is null ? null : plan?.ShortfallDays };
    }

    private IQueryable<ChecklistItem> Items(Guid separationId) =>
        db.Set<ChecklistItem>().AsNoTracking().Where(i => db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.SeparationId == separationId && c.Status != ChecklistStatuses.Cancelled));

    private async Task<List<object>> InterviewAsync(Separation separation, CancellationToken ct)
    {
        var items = await Items(separation.Id).Where(i => i.OwnerKind == ChecklistOwnerKinds.Employee && i.ActionKind != null && InterviewKinds.Contains(i.ActionKind))
            .OrderBy(i => i.DueDate).ThenBy(i => i.Seq).ThenBy(i => i.Id).ToListAsync(ct).ConfigureAwait(false);
        var itemIds = items.Select(i => i.Id).ToList();
        var answers = await ChecklistActions.OwnResponses(db, separation.EmploymentId, ChecklistStatuses.Offboarding).Where(r => itemIds.Contains(r.ContextId)).OrderBy(r => r.CreatedAt)
            .Select(r => new { r.ContextId, r.Status }).ToListAsync(ct).ConfigureAwait(false);
        return [.. items.Select(i => (object)new
        {
            itemId = i.Id, kind = i.ActionKind == ChecklistActionKinds.CheckIn ? "meeting" : "form", title = ChecklistTemplateService.TextFrom(i.TitleI18n), day = i.DueDate, status = i.Status,
            form = i.ActionKind == ChecklistActionKinds.CheckIn ? null : answers.Find(a => a.ContextId == i.Id) is not { } a ? "not_started" : a.Status == "draft" ? "draft" : "sent",
            rowVersion = i.RowVersion,
        })];
    }

    private async Task<object?> ProgressAsync(Separation separation, CancellationToken ct)
    {
        var states = await Items(separation.Id).Select(i => i.Status).ToListAsync(ct).ConfigureAwait(false);
        return states.Count == 0 ? null : new { total = states.Count, closed = states.Count(s => s != ChecklistStatuses.Pending) };
    }

    private async Task<object?> SettlementAsync(Guid employmentId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(SettlementPermissions.Acknowledge, ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = await db.Set<FinalSettlement>().AsNoTracking().Where(s => s.EmploymentId == employmentId && s.Status != SettlementStatuses.Cancelled).OrderByDescending(s => s.CreatedAt)
            .Select(s => new { s.Status, s.AcknowledgedAt }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return row is null ? null : new { status = MyExitRules.Settlement(row.Status), acknowledged = row.AcknowledgedAt is not null };
    }
}
