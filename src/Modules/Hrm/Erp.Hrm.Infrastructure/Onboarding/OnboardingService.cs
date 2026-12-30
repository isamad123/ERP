using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Onboarding;

/// <summary>
/// The buddy of a new hire and the pre-boarding page (slice S1.73b; FR-HRM-ONB-02, ONB-10, R-1274 to R-1278). HR names a buddy (one at a time: naming another ends the first in the same
/// transaction; the history is kept) inside its data scope; the buddy and the new hire are told. A person sees the new hires they are buddy to as counts and dates only (never what a task
/// says), and the new hire sees their own onboarding items with whether the record each asks for really exists (<see cref="ChecklistActions"/>). The date is the company's (injected clock).
/// </summary>
internal sealed class OnboardingService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IFormResponseService forms,
    IHeldChanges held) : IOnboardingService
{
    private static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> BuddiesOfAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(OnboardingPermissions.BuddiesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, OnboardingPermissions.BuddiesRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<OnboardingBuddy>().AsNoTracking().Where(b => b.EmploymentId == employmentId).OrderByDescending(b => b.AssignedOn).ThenByDescending(b => b.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await NamesAsync(rows.Select(r => r.BuddyEmploymentId), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId,
            items = rows.Select(r => new
            {
                id = r.Id,
                buddyEmploymentId = r.BuddyEmploymentId,
                buddyEmployeeNo = people.GetValueOrDefault(r.BuddyEmploymentId).No,
                buddyName = people.GetValueOrDefault(r.BuddyEmploymentId).Name,
                assignedOn = r.AssignedOn,
                endedOn = r.EndedOn,
                endReason = r.EndReason,
                status = r.Status,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> AssignBuddyAsync(Guid employmentId, BuddyAssign request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(OnboardingPermissions.BuddiesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.BuddyEmploymentId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["buddyEmploymentId"] = [PersonService.Required] });
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > 500 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.TooLong] });
        }

        var hire = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (hire is null || !await scope.AllowsActionAsync(hire, EmploymentAccess.Scope, OnboardingPermissions.BuddiesManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var buddy = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.BuddyEmploymentId, cancellationToken).ConfigureAwait(false);
        if (buddy is null || !await scope.AllowsAsync(buddy, EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["buddyEmploymentId"] = ["errors.data.not_found"] });
        }

        if (OnboardingRules.BuddyCheck(new BuddyFacts(hire.Id, hire.CompanyId, hire.Status), new BuddyFacts(buddy.Id, buddy.CompanyId, buddy.Status)) is { } refused)
        {
            return PeopleResult.Conflict(refused);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(hire.CompanyId, now, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {hire.Id} for update", cancellationToken).ConfigureAwait(false);
            var active = await db.Set<OnboardingBuddy>().Where(b => b.EmploymentId == hire.Id && b.Status == "active").ToListAsync(cancellationToken).ConfigureAwait(false);
            if (active.Any(b => b.BuddyEmploymentId == buddy.Id))
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                return new PeopleResult(PeopleOutcome.Done, Body: new { status = "unchanged", employmentId = hire.Id, buddyEmploymentId = buddy.Id });
            }

            foreach (var old in active)
            {
                old.Status = "ended";
                old.EndedOn = today < old.AssignedOn ? old.AssignedOn : today;
                old.EndReason = "replaced";
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            if (active.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var row = new OnboardingBuddy
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = hire.CompanyId,
                EmploymentId = hire.Id,
                BuddyEmploymentId = buddy.Id,
                AssignedOn = today,
                Status = "active",
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now),
                OccurredAt = now,
                EventType = OnboardingEvents.BuddyAssigned,
                AggregateType = OnboardingEvents.AggregateType,
                AggregateId = row.Id,
                Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
                {
                    ["employee_no"] = hire.EmployeeNo,
                    ["company_id"] = hire.CompanyId,
                    ["employee_user_id"] = hire.UserRef,
                    ["buddy_user_id"] = buddy.UserRef,
                    ["link"] = "/me/preboarding",
                }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { status = "assigned", id = row.Id, employmentId = hire.Id, buddyEmploymentId = buddy.Id, assignedOn = today });
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> EndBuddyAsync(Guid employmentId, BuddyEnd request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(OnboardingPermissions.BuddiesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > 500 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.TooLong] });
        }

        var hire = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (hire is null || !await scope.AllowsActionAsync(hire, EmploymentAccess.Scope, OnboardingPermissions.BuddiesManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var row = await db.Set<OnboardingBuddy>().FirstOrDefaultAsync(b => b.EmploymentId == employmentId && b.Status == "active", cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.Conflict(OnboardingErrors.NoActiveBuddy);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(hire.CompanyId, now, cancellationToken).ConfigureAwait(false);
        row.Status = "ended";
        row.EndedOn = today < row.AssignedOn ? row.AssignedOn : today;
        row.EndReason = string.IsNullOrEmpty(reason) ? null : reason;
        EmploymentApplier.Bump(row, now, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { status = "ended", employmentId, endedOn = row.EndedOn });
    }

    public async Task<PeopleResult> MyBuddiesAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(OnboardingPermissions.BuddiesReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var me = actor.UserId;
        var mine = db.Set<Employment>().Where(e => e.UserRef == me).Select(e => e.Id);
        var rows = await db.Set<OnboardingBuddy>().AsNoTracking().Where(b => b.Status == "active" && mine.Contains(b.BuddyEmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var hires = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && Current.Contains(e.Status)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(hires.Select(h => h.Id), cancellationToken).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var hire in hires.OrderBy(h => h.JoiningDate).ThenBy(h => h.EmployeeNo, StringComparer.Ordinal))
        {
            var today = await applier.TodayAsync(hire.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            var open = await (from i in db.Set<ChecklistItem>().AsNoTracking()
                              join c in db.Set<Checklist>().AsNoTracking() on i.ChecklistId equals c.Id
                              where c.EmploymentId == hire.Id && c.Kind == ChecklistStatuses.Onboarding && c.Status == ChecklistStatuses.Open && i.Status == ChecklistStatuses.Pending
                              select i.DueDate).ToListAsync(cancellationToken).ConfigureAwait(false);
            items.Add(new
            {
                employmentId = hire.Id,
                employeeNo = hire.EmployeeNo,
                name = names.GetValueOrDefault(hire.Id).Name,
                joiningDate = hire.JoiningDate,
                status = hire.Status,
                openItems = open.Count,
                overdueItems = open.Count(d => d < today),
                nextDue = open.Count == 0 ? (DateOnly?)null : open.Min(),
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> MyPreboardingAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ItemsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var me = actor.UserId;
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == me && (e.Status == "pre_joining" || e.Status == "active")).OrderBy(e => e.JoiningDate).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<object>();
        foreach (var e in employments)
        {
            var checklist = await db.Set<Checklist>().AsNoTracking().FirstOrDefaultAsync(c => c.EmploymentId == e.Id && c.Kind == ChecklistStatuses.Onboarding && c.Status == ChecklistStatuses.Open, cancellationToken).ConfigureAwait(false);
            if (checklist is null)
            {
                continue;
            }

            var today = await applier.TodayAsync(e.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            var items = await db.Set<ChecklistItem>().AsNoTracking().Where(i => i.ChecklistId == checklist.Id && i.OwnerKind == ChecklistOwnerKinds.Employee).OrderBy(i => i.DueDate).ThenBy(i => i.Seq).ToListAsync(cancellationToken).ConfigureAwait(false);
            var views = new List<object>();
            foreach (var i in items)
            {
                var done = i.Status == ChecklistStatuses.Pending && i.ActionKind is not null && ChecklistActionKinds.Checkable.Contains(i.ActionKind)
                    && await ChecklistActions.IsDoneAsync(db, held, e.Id, i.Id, i.ActionKind, i.ActionRef, today, cancellationToken).ConfigureAwait(false);
                views.Add(new
                {
                    id = i.Id,
                    title = ChecklistTemplateService.TextFrom(i.TitleI18n),
                    dueDate = i.DueDate,
                    status = i.Status,
                    overdue = i.Status == ChecklistStatuses.Pending && i.DueDate < today,
                    actionKind = i.ActionKind,
                    actionRef = i.ActionRef,
                    actionDone = i.ActionKind is null || !ChecklistActionKinds.Checkable.Contains(i.ActionKind) ? (bool?)null : (i.Status != ChecklistStatuses.Pending || done),
                    rowVersion = i.RowVersion,
                });
            }

            var buddyRow = await db.Set<OnboardingBuddy>().AsNoTracking().FirstOrDefaultAsync(b => b.EmploymentId == e.Id && b.Status == "active", cancellationToken).ConfigureAwait(false);
            var buddyNames = buddyRow is null ? [] : await NamesAsync([buddyRow.BuddyEmploymentId], cancellationToken).ConfigureAwait(false);
            result.Add(new
            {
                employmentId = e.Id,
                employeeNo = e.EmployeeNo,
                status = e.Status,
                joiningDate = e.JoiningDate,
                daysToJoining = e.JoiningDate.DayNumber - today.DayNumber,
                checklistId = checklist.Id,
                buddy = buddyRow is null ? null : new { employeeNo = buddyNames.GetValueOrDefault(buddyRow.BuddyEmploymentId).No, name = buddyNames.GetValueOrDefault(buddyRow.BuddyEmploymentId).Name, since = buddyRow.AssignedOn },
                progress = new { total = items.Count, closed = items.Count(i => i.Status != ChecklistStatuses.Pending) },
                items = views,
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { employments = result });
    }

    public async Task<PeopleResult> StartFormAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ItemsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var item = await db.Set<ChecklistItem>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
        var checklist = item is null ? null : await db.Set<Checklist>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == item.ChecklistId, cancellationToken).ConfigureAwait(false);
        var employment = checklist is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == checklist.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (item is null || checklist is null || employment is null || employment.UserRef != actor.UserId || item.OwnerKind != ChecklistOwnerKinds.Employee)
        {
            return PeopleResult.NotFound;
        }

        if (item.ActionKind is not (ChecklistActionKinds.Form or ChecklistActionKinds.Survey) || string.IsNullOrEmpty(item.ActionRef))
        {
            return PeopleResult.Conflict(OnboardingErrors.NotAForm);
        }

        var existing = await ChecklistActions.OwnResponses(db, employment.Id, checklist.Kind).Where(r => r.ContextId == item.Id)
            .OrderBy(r => r.CreatedAt).Select(r => r.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (existing != Guid.Empty)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { responseId = existing, started = false });
        }

        var formId = await db.Set<FormDefinition>().AsNoTracking().Where(f => f.CompanyId == employment.CompanyId && f.Code == item.ActionRef && f.IsActive && !f.IsDeleted).Select(f => (Guid?)f.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (formId is null)
        {
            return PeopleResult.Conflict(OnboardingErrors.FormMissing);
        }

        var started = await forms.StartAsync(new FormResponseStartRequest(null, formId, employment.Id, employment.Id, ChecklistActions.ContextOf(checklist.Kind), item.Id), cancellationToken).ConfigureAwait(false);
        return started.Succeeded
            ? new PeopleResult(PeopleOutcome.Done, Body: new { responseId = started.ResponseId, started = true })
            : PeopleResult.Conflict(started.Error ?? "errors.data.rejected");
    }

    /// <summary>Employee numbers and display names of employments (the person's first and last name).</summary>
    private async Task<Dictionary<Guid, (string No, string Name)>> NamesAsync(IEnumerable<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.Distinct().ToList();
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          where ids.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => (r.EmployeeNo, string.Create(CultureInfo.InvariantCulture, $"{r.FirstName} {r.LastName}").Trim()));
    }
}
