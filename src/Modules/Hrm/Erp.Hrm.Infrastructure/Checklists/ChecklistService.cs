using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// Checklists and their items (slice S1.25a Build items 2 and 3; FR-HRM-ONB-01, ONB-04). HR sees the checklists inside the data scope of its grant on <c>hrm.checklists</c> and starts one from a template of
/// its choice; every owner sees "my checklist tasks": the items assigned to them, the employee's own and the line manager's by their link to the employment, and the unclaimed items of the roles they hold
/// in the employee's company (first to claim takes it, ruling Q3). An item is done, not applicable (a note is required) or waived (HR only, a reason is required, never on one's own checklist). A
/// checklist completes when every item is closed. Dates are the company's (injected clock, the company's time zone). The generated writes of the tables are closed.
/// </summary>
internal sealed class ChecklistService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IRoleDirectory roles,
    IFieldAccess fields,
    ChecklistLauncher launcher,
    EmploymentApplier applier,
    IHeldChanges held) : IChecklistService
{
    private const int PageLimit = 200;
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> OverviewAsync(ChecklistQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<Checklist>().AsNoTracking(), ChecklistAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(query.Kind))
        {
            q = q.Where(c => c.Kind == query.Kind);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(c => c.Status == query.Status);
        }

        if (query.EmploymentId is { } employmentId)
        {
            q = q.Where(c => c.EmploymentId == employmentId);
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var rows = await q.OrderBy(c => c.Status == ChecklistStatuses.Open ? 0 : 1).ThenByDescending(c => c.CreatedAt).ThenBy(c => c.Id)
            .Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new ChecklistPage(await ViewsAsync(rows, withItems: false, cancellationToken).ConfigureAwait(false), total));
    }

    public async Task<PeopleResult> OfEmploymentAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        var probe = employment is null ? null : new Checklist { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (probe is null || !await scope.AllowsAsync(probe, ChecklistAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // an employee outside the caller's scope is not shown to exist
        }

        var q = await scope.ApplyAsync(db.Set<Checklist>().AsNoTracking().Where(c => c.EmploymentId == employmentId), ChecklistAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await q.OrderBy(c => c.Kind).ThenByDescending(c => c.CreatedAt).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await ViewsAsync(rows, withItems: true, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> TasksAsync(TaskQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var now = clock.UtcNow;
        IQueryable<ChecklistItem> items;
        if (query.Mine)
        {
            if (!await permissions.HasPermissionAsync(ChecklistPermissions.ItemsRead, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            items = db.Set<ChecklistItem>().AsNoTracking().Where(i => db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.Status == ChecklistStatuses.Open));
            items = await MineAsync(items, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (!await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsRead, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            var checklists = await scope.ApplyActionAsync(db.Set<Checklist>().AsNoTracking(), ChecklistAccess.Scope, ChecklistPermissions.ItemsRead, Source, cancellationToken).ConfigureAwait(false);
            items = db.Set<ChecklistItem>().AsNoTracking().Where(i => checklists.Any(c => c.Id == i.ChecklistId));
        }

        if (query.ChecklistId is { } checklistId)
        {
            items = items.Where(i => i.ChecklistId == checklistId);
        }

        if (query.EmploymentId is { } employmentId)
        {
            items = items.Where(i => db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.EmploymentId == employmentId));
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            items = items.Where(i => i.Status == query.Status);
        }

        // The company's own date decides "overdue"; a window a day wider than any company's date keeps the rows that could match inside the read limit, the exact answer is given below.
        if (query.Overdue == true)
        {
            var utcToday = DateOnly.FromDateTime(now.UtcDateTime);
            items = items.Where(i => i.Status == ChecklistStatuses.Pending && i.DueDate < utcToday.AddDays(2));
        }

        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var ordered = items.OrderBy(i => i.Status == ChecklistStatuses.Pending ? 0 : 1).ThenBy(i => i.DueDate).ThenBy(i => i.Seq).ThenBy(i => i.Id);
        var rows = await ordered.Take(2000).ToListAsync(cancellationToken).ConfigureAwait(false);
        var views = await TaskViewsAsync(rows, now, cancellationToken).ConfigureAwait(false);
        if (query.Mine)
        {
            views = [.. views.Where(v => v.Mine)]; // the roles' companies are checked here (a role held for another company does not count)
        }

        if (query.Overdue is { } wantOverdue)
        {
            views = [.. views.Where(v => v.Overdue == wantOverdue)];
        }

        var page = views.Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new TaskPage(page, views.Count));
    }

    // ------------------------------------------------------------------ writes: checklists

    public async Task<PeopleResult> StartAsync(Guid employmentId, ChecklistStart request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var kind = string.IsNullOrEmpty(request.Kind) ? ChecklistStatuses.Onboarding : request.Kind;
        if (kind != ChecklistStatuses.Onboarding)
        {
            // An offboarding checklist starts when a separation is accepted (S1.25b), never by hand.
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [ChecklistErrors.KindInvalid] });
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        var probe = employment is null ? null : new Checklist { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (employment is null || probe is null || !await scope.AllowsAsync(probe, ChecklistAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return PeopleResult.Conflict(ChecklistErrors.EmploymentClosed);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
        LaunchResult result;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            result = await launcher.LaunchAsync(employment, kind, request.TemplateId, null, request.AnchorDate ?? employment.JoiningDate, today, now, actor.UserId, null, cancellationToken).ConfigureAwait(false);
            if (result.Checklist is not null)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ChecklistErrors.AlreadyStarted); // a second start at the same moment: the database keeps one
        }

        if (result.Checklist is null)
        {
            db.ChangeTracker.Clear();
            return result.Error switch
            {
                ChecklistErrors.AlreadyStarted => PeopleResult.Conflict(result.Error),
                ChecklistErrors.NoTemplate or ChecklistErrors.TemplateUnknown => PeopleResult.Fields(new Dictionary<string, string[]> { ["templateId"] = [result.Error!] }),
                _ => PeopleResult.Invalid(result.Error!),
            };
        }

        var id = result.Checklist.Id;
        db.ChangeTracker.Clear();
        var fresh = await db.Set<Checklist>().AsNoTracking().FirstAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: (await ViewsAsync([fresh], withItems: true, cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> CancelAsync(Guid checklistId, TaskDecision request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Checklist>().FirstOrDefaultAsync(c => c.Id == checklistId, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ChecklistAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (request.RowVersion is { } expected && row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != ChecklistStatuses.Open)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ChecklistErrors.ChecklistClosed);
        }

        row.Status = ChecklistStatuses.Cancelled;
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        return await SaveAsync(row, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ writes: items

    public async Task<PeopleResult> ClaimAsync(Guid itemId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.ItemsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var load = await LoadAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (load.Failure is not null)
        {
            return load.Failure;
        }

        var (item, _, _, _) = load.Value;
        if (item.OwnerUserId is not null)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ChecklistErrors.AlreadyClaimed);
        }

        var open = Open(load.Value);
        if (open is not null)
        {
            db.ChangeTracker.Clear();
            return open;
        }

        var now = clock.UtcNow;
        item.OwnerUserId = actor.UserId;
        item.ClaimedAt = now;
        EmploymentApplier.Bump(item, now, actor.UserId);
        return await SaveItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> DoneAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken) =>
        CloseAsync(itemId, request, ChecklistStatuses.Done, cancellationToken);

    public Task<PeopleResult> NotApplicableAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken) =>
        CloseAsync(itemId, request, ChecklistStatuses.NotApplicable, cancellationToken);

    public Task<PeopleResult> WaiveAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken) =>
        CloseAsync(itemId, request, ChecklistStatuses.Waived, cancellationToken);

    private async Task<PeopleResult> CloseAsync(Guid itemId, TaskDecision request, string status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var waive = status == ChecklistStatuses.Waived;
        if (!await permissions.HasPermissionAsync(waive ? ChecklistPermissions.ItemsWaive : ChecklistPermissions.ItemsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var note = request.Note?.Trim();
        if (note is { Length: > ChecklistRules.MostNote })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [ChecklistErrors.NoteTooLong] });
        }

        if (status != ChecklistStatuses.Done && string.IsNullOrEmpty(note))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [waive ? ChecklistErrors.ReasonRequired : ChecklistErrors.NoteRequired] });
        }

        var load = await LoadAsync(itemId, cancellationToken, requireMine: !waive).ConfigureAwait(false);
        if (load.Failure is not null)
        {
            return load.Failure;
        }

        var (item, checklist, employment, _) = load.Value;
        if (request.RowVersion is { } expected && item.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (waive)
        {
            // HR within its data scope, never on its own checklist (FR-XM-32 in spirit: nobody waives their own tasks).
            if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(ChecklistErrors.OwnChecklist);
            }

            // The right to waive is asked for this checklist: through a role whose own company and data scope cover it (R-3477).
            if (!await scope.AllowsAsync(checklist, ChecklistAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false)
                || !await scope.AllowsActionAsync(checklist, ChecklistAccess.Scope, ChecklistPermissions.ItemsWaive, Source, cancellationToken).ConfigureAwait(false))
            {
                db.ChangeTracker.Clear();
                return PeopleResult.NotFound;
            }
        }

        var open = Open(load.Value);
        if (open is not null)
        {
            db.ChangeTracker.Clear();
            return open;
        }

        var now = clock.UtcNow;
        if (status == ChecklistStatuses.Done && item.ActionKind is not null
            && !await ChecklistActions.IsDoneAsync(db, held, employment.Id, item.Id, item.ActionKind, item.ActionRef, await applier.TodayAsync(checklist.CompanyId, now, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ChecklistErrors.ActionNotDone); // S1.73b: what the item asks for is not there yet (HR can waive it with a reason)
        }

        if (!waive && item.OwnerUserId is null)
        {
            item.OwnerUserId = actor.UserId; // completing an unclaimed item claims it
            item.ClaimedAt = now;
        }

        item.Status = status;
        item.CompletedBy = actor.UserId;
        item.CompletedAt = now;
        item.Notes = string.IsNullOrEmpty(note) ? item.Notes : note;
        EmploymentApplier.Bump(item, now, actor.UserId);

        var stillOpen = await db.Set<ChecklistItem>().AnyAsync(i => i.ChecklistId == checklist.Id && i.Id != item.Id && i.Status == ChecklistStatuses.Pending, cancellationToken).ConfigureAwait(false);
        if (!stillOpen)
        {
            checklist.Status = ChecklistStatuses.Completed;
            checklist.CompletedAt = now;
            EmploymentApplier.Bump(checklist, now, actor.UserId);
            applier.RaiseFor(ChecklistEvents.Completed, ChecklistEvents.AggregateType, checklist.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["checklist_id"] = checklist.Id,
                ["employment_id"] = employment.Id,
                ["company_id"] = checklist.CompanyId,
                ["employee_no"] = employment.EmployeeNo,
                ["checklist_kind"] = checklist.Kind,
                ["link"] = $"/people/onboarding?checklist={checklist.Id}",
            });
        }

        return await SaveItemAsync(item, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The caller's items among <paramref name="items"/>: assigned to them, the employee's own, a report's (as line manager), or unclaimed ones of a role they hold (company checked after reading).</summary>
    private async Task<IQueryable<ChecklistItem>> MineAsync(IQueryable<ChecklistItem> items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var me = actor.UserId;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var myEmployments = db.Set<Employment>().Where(e => e.UserRef == me).Select(e => e.Id);
        var reports = db.Set<EmploymentAssignment>().Where(a => a.ValidFrom <= today.AddDays(1) && (a.ValidTo == null || a.ValidTo > today) && a.ManagerEmploymentId != null && myEmployments.Contains(a.ManagerEmploymentId.Value)).Select(a => a.EmploymentId);
        var assignments = await roles.AssignmentsOfAsync(me, now, null, cancellationToken).ConfigureAwait(false);
        var roleIds = assignments.Select(a => a.RoleId).Distinct().ToList();
        return items.Where(i => i.OwnerUserId == me
            || (i.OwnerUserId == null && i.OwnerKind == ChecklistOwnerKinds.Employee && db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && myEmployments.Contains(c.EmploymentId)))
            || (i.OwnerUserId == null && i.OwnerKind == ChecklistOwnerKinds.Manager && db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && reports.Contains(c.EmploymentId)))
            || (i.OwnerUserId == null && i.OwnerRoleId != null && roleIds.Contains(i.OwnerRoleId.Value)));
    }

    /// <summary>The loaded item with its checklist, employment and whether it is the caller's; failures are NotFound (not visible at all) or Forbidden (visible to HR, not the caller's).</summary>
    private async Task<(Loaded Value, PeopleResult? Failure)> LoadAsync(Guid itemId, CancellationToken cancellationToken, bool requireMine = true)
    {
        var item = await db.Set<ChecklistItem>().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
        var checklist = item is null ? null : await db.Set<Checklist>().FirstOrDefaultAsync(c => c.Id == item.ChecklistId, cancellationToken).ConfigureAwait(false);
        var employment = checklist is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == checklist.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (item is null || checklist is null || employment is null)
        {
            return (default, PeopleResult.NotFound);
        }

        var now = clock.UtcNow;
        var mine = await IsMineAsync(item, checklist, employment, now, cancellationToken).ConfigureAwait(false);
        if (!mine)
        {
            var visible = await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsRead, cancellationToken).ConfigureAwait(false)
                && await scope.AllowsAsync(checklist, ChecklistAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            if (!visible || requireMine)
            {
                db.ChangeTracker.Clear();
                return (default, visible ? PeopleResult.Forbidden(ChecklistErrors.NotYourItem) : PeopleResult.NotFound);
            }
        }

        return (new Loaded(item, checklist, employment, mine), null);
    }

    private async Task<bool> IsMineAsync(ChecklistItem item, Checklist checklist, Employment employment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var me = actor.UserId;
        if (item.OwnerUserId is { } owner)
        {
            return owner == me;
        }

        switch (item.OwnerKind)
        {
            case ChecklistOwnerKinds.Employee:
                return employment.UserRef == me;
            case ChecklistOwnerKinds.Manager:
                var today = await applier.TodayAsync(checklist.CompanyId, now, cancellationToken).ConfigureAwait(false);
                return await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, cancellationToken).ConfigureAwait(false) == me;
        }

        if (item.OwnerRoleId is not { } role)
        {
            return false;
        }

        var assignments = await roles.AssignmentsOfAsync(me, now, null, cancellationToken).ConfigureAwait(false);
        return assignments.Any(a => a.RoleId == role && (a.CompanyId is null || a.CompanyId == checklist.CompanyId));
    }

    /// <summary>
    /// Who may read and add the files of one item (slice S1.70b; FR-HRM-ONB-15 "with evidence", owner type <c>hrm.checklist_items</c>): the person who may complete the item adds
    /// files while the item and its checklist are open, and reads them; HR reads them inside the data scope of its grant on the checklists. Null when the item does not exist.
    /// </summary>
    internal async Task<Erp.Kernel.Contracts.Documents.AttachmentOwnerAccess?> FileAccessAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var item = await db.Set<ChecklistItem>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
        var checklist = item is null ? null : await db.Set<Checklist>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == item.ChecklistId, cancellationToken).ConfigureAwait(false);
        var employment = checklist is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == checklist.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (item is null || checklist is null || employment is null)
        {
            return null;
        }

        var mine = await IsMineAsync(item, checklist, employment, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var reader = await permissions.HasPermissionAsync(ChecklistPermissions.ChecklistsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(checklist, ChecklistAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            && await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.Checklists, ChecklistAccess.Scope, "read", checklist, cancellationToken).ConfigureAwait(false); // S1.84a, R-2280
        var open = checklist.Status == ChecklistStatuses.Open && item.Status == ChecklistStatuses.Pending;
        var writer = mine && open && await permissions.HasPermissionAsync(ChecklistPermissions.ItemsUpdate, cancellationToken).ConfigureAwait(false);
        return new(checklist.CompanyId, mine || reader, writer, mine || reader);
    }

    /// <summary>A conflict answer when the item or its checklist is no longer open; null when it still can be worked.</summary>
    private static PeopleResult? Open(Loaded value) =>
        value.Checklist.Status != ChecklistStatuses.Open ? PeopleResult.Conflict(ChecklistErrors.ChecklistClosed)
        : value.Item.Status != ChecklistStatuses.Pending ? PeopleResult.Conflict(ChecklistErrors.ItemClosed)
        : null;

    private async Task<PeopleResult> SaveItemAsync(ChecklistItem item, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        var id = item.Id;
        db.ChangeTracker.Clear();
        var fresh = await db.Set<ChecklistItem>().AsNoTracking().FirstAsync(i => i.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: (await TaskViewsAsync([fresh], clock.UtcNow, cancellationToken).ConfigureAwait(false))[0]);
    }

    private async Task<PeopleResult> SaveAsync(Checklist row, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        var id = row.Id;
        db.ChangeTracker.Clear();
        var fresh = await db.Set<Checklist>().AsNoTracking().FirstAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: (await ViewsAsync([fresh], withItems: false, cancellationToken).ConfigureAwait(false))[0]);
    }

    private async Task<IReadOnlyList<ChecklistView>> ViewsAsync(List<Checklist> rows, bool withItems, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var now = clock.UtcNow;
        var ids = rows.Select(c => c.Id).ToList();
        var items = await db.Set<ChecklistItem>().AsNoTracking().Where(i => ids.Contains(i.ChecklistId)).OrderBy(i => i.DueDate).ThenBy(i => i.Seq).ThenBy(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var employmentIds = rows.Select(c => c.EmploymentId).Distinct().ToList();
        var employmentNos = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var templateIds = rows.Select(c => c.TemplateId).Distinct().ToList();
        var templateCodes = await db.Set<ChecklistTemplate>().AsNoTracking().Where(t => templateIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Code, cancellationToken).ConfigureAwait(false);
        var todays = new Dictionary<Guid, DateOnly>();
        foreach (var company in rows.Select(c => c.CompanyId).Distinct())
        {
            todays[company] = await applier.TodayAsync(company, now, cancellationToken).ConfigureAwait(false);
        }

        var taskViews = withItems ? (await TaskViewsAsync(items, now, cancellationToken).ConfigureAwait(false)).ToLookup(t => t.ChecklistId) : null;
        return [.. rows.Select(c =>
        {
            var mine = items.Where(i => i.ChecklistId == c.Id).ToList();
            var progress = ChecklistRules.Progress(mine.Select(i => (i.Status, i.DueDate)), todays[c.CompanyId]);
            return new ChecklistView(c.Id, c.CompanyId, c.EmploymentId, employmentNos.GetValueOrDefault(c.EmploymentId, string.Empty), c.Kind, c.Status, c.TemplateId, templateCodes.GetValueOrDefault(c.TemplateId, string.Empty),
                c.AnchorDate, c.SeparationId, c.CreatedAt, c.CompletedAt, progress, c.RowVersion, taskViews?[c.Id].ToList());
        })];
    }

    /// <summary>Views of items; "mine" is worked out for the caller (assigned, the employee's own, the line manager's, or a role they hold).</summary>
    private async Task<List<TaskView>> TaskViewsAsync(List<ChecklistItem> rows, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var checklistIds = rows.Select(i => i.ChecklistId).Distinct().ToList();
        var checklists = await db.Set<Checklist>().AsNoTracking().Where(c => checklistIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        var employmentIds = checklists.Values.Select(c => c.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var assignments = await roles.AssignmentsOfAsync(actor.UserId, now, null, cancellationToken).ConfigureAwait(false);
        var todays = new Dictionary<Guid, DateOnly>();
        var managers = new Dictionary<Guid, Guid?>();
        var me = actor.UserId;
        var views = new List<TaskView>(rows.Count);
        var exitNotes = await ExitNotesReadableAsync(rows.Where(i => i.Notes is not null && IsInterview(i, checklists[i.ChecklistId])).Select(i => employments[checklists[i.ChecklistId].EmploymentId]).Distinct(), cancellationToken).ConfigureAwait(false);
        foreach (var i in rows)
        {
            var c = checklists[i.ChecklistId];
            var e = employments[c.EmploymentId];
            if (!todays.TryGetValue(c.CompanyId, out var today))
            {
                todays[c.CompanyId] = today = await applier.TodayAsync(c.CompanyId, now, cancellationToken).ConfigureAwait(false);
            }

            bool mine;
            if (i.OwnerUserId is { } owner)
            {
                mine = owner == me;
            }
            else if (i.OwnerKind == ChecklistOwnerKinds.Employee)
            {
                mine = e.UserRef == me;
            }
            else if (i.OwnerKind == ChecklistOwnerKinds.Manager)
            {
                if (!managers.TryGetValue(e.Id, out var manager))
                {
                    managers[e.Id] = manager = await DocumentJobContext.ManagerUserAsync(db, e.Id, today, cancellationToken).ConfigureAwait(false);
                }

                mine = manager == me;
            }
            else
            {
                mine = i.OwnerRoleId is { } role && assignments.Any(a => a.RoleId == role && (a.CompanyId is null || a.CompanyId == c.CompanyId));
            }

            var unclaimed = i.OwnerUserId is null && i.OwnerRoleId is not null;
            views.Add(new TaskView(i.Id, i.ChecklistId, e.Id, e.EmployeeNo, c.Kind, i.Seq ?? 0, ChecklistTemplateService.TextFrom(i.TitleI18n), i.OwnerKind ?? string.Empty, i.OwnerUserId, unclaimed, mine, i.DueDate,
                i.IsClearance, i.Status, i.Status == ChecklistStatuses.Pending && i.DueDate < today, IsInterview(i, c) && !exitNotes.Contains(e.Id) ? null : i.Notes, i.CompletedAt, i.RowVersion, i.ActionKind, i.ActionRef,
                await OwnActionDoneAsync(i, c, e, today, cancellationToken).ConfigureAwait(false)));
        }

        return views;
    }

    /// <summary>
    /// Whether what the person's own open task asks for is really there (G30, FR-HRM-ONB-05): said to that person only. For everybody else it is empty, so nobody learns from a list whether a
    /// leaver has written the exit form (R-1742).
    /// </summary>
    private async Task<bool?> OwnActionDoneAsync(ChecklistItem item, Checklist checklist, Employment employment, DateOnly today, CancellationToken cancellationToken) =>
        item.Status == ChecklistStatuses.Pending && item.OwnerKind == ChecklistOwnerKinds.Employee && employment.UserRef == actor.UserId
        && item.ActionKind is { } kind && ChecklistActionKinds.Checkable.Contains(kind)
            ? await ChecklistActions.IsDoneAsync(db, held, checklist.EmploymentId, item.Id, kind, item.ActionRef, today, cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>The leaver's own exit form, survey or interview of an offboarding checklist: its note is theirs to HR (review S1.71c M4, R-1755).</summary>
    private static bool IsInterview(ChecklistItem item, Checklist checklist) => checklist.Kind == ChecklistStatuses.Offboarding && item.OwnerKind == ChecklistOwnerKinds.Employee
        && item.ActionKind is ChecklistActionKinds.Form or ChecklistActionKinds.Survey or ChecklistActionKinds.CheckIn;

    /// <summary>The leavers whose interview notes the caller reads: themself, and the people whose exit data they may read (<c>hrm.separations.exit_data</c> in scope). Never the line manager as such.</summary>
    private async Task<HashSet<Guid>> ExitNotesReadableAsync(IEnumerable<Employment> leavers, CancellationToken cancellationToken)
    {
        var readable = new HashSet<Guid>();
        bool? hr = null;
        foreach (var leaver in leavers)
        {
            if (leaver.UserRef == actor.UserId
                || ((hr ??= await permissions.HasPermissionAsync(SeparationPermissions.ExitData, cancellationToken).ConfigureAwait(false)) == true
                    && await scope.AllowsAsync(new Separation { CompanyId = leaver.CompanyId, EmploymentId = leaver.Id }, SeparationAccess.Scope, "exit_data", Source, cancellationToken).ConfigureAwait(false)))
            {
                readable.Add(leaver.Id);
            }
        }

        return readable;
    }

    private readonly record struct Loaded(ChecklistItem Item, Checklist Checklist, Employment Employment, bool Mine)
    {
        public void Deconstruct(out ChecklistItem item, out Checklist checklist, out Employment employment, out bool mine) => (item, checklist, employment, mine) = (Item, Checklist, Employment, Mine);
    }
}
