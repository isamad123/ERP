using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// The compliance calendar (slice S1.46a Build item 1; FR-HRM-CPL-01): obligations per legal entity (authority, recurrence, reminder lead days, owner role, template code), the tasks made from them
/// per period, completion with a clean proof file, "not applicable" with a reason and giving a task to a person. No statutory deadline, rate or format is built in (AS-4, R-002): a company's list is what
/// the customer enters or a validated pack provides; none is preselected (Q5). Obligations are never deleted: retiring switches one off and closes its untouched future tasks.
/// </summary>
internal sealed class ComplianceService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IRoleDirectory roles,
    IRecordFiles recordFiles,
    ISettings settings,
    EmploymentApplier applier) : IComplianceService
{
    private const string Concurrency = PersonService.Concurrency;
    private const int Most = 500;
    private const int PageLimit = 200;

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ obligations

    public async Task<PeopleResult> ListObligationsAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<ComplianceObligation>().AsNoTracking(), ComplianceObligationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (!includeInactive)
        {
            q = q.Where(o => o.IsActive);
        }

        var rows = await q.OrderBy(o => o.CompanyId).ThenBy(o => o.Code).Take(Most).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = await ObligationViewsAsync(rows, cancellationToken).ConfigureAwait(false),
            // R-3262 (gap B4): the roles an obligation can belong to, id and names only, for whoever makes or changes obligations.
            roles = await permissions.HasPermissionAsync(CompliancePermissions.ObligationsCreate, cancellationToken).ConfigureAwait(false)
                || await permissions.HasPermissionAsync(CompliancePermissions.ObligationsUpdate, cancellationToken).ConfigureAwait(false)
                ? await roles.ActiveAsync(cancellationToken).ConfigureAwait(false) : null,
        });
    }

    public async Task<PeopleResult> GetObligationAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ComplianceObligation>().AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ComplianceObligationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await ObligationViewsAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> CreateObligationAsync(ObligationWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = Check(request, isNew: true);
        if (request.CompanyId is not { } companyId || companyId == Guid.Empty)
        {
            errors["companyId"] = [ComplianceErrors.CompanyRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var row = new ComplianceObligation
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = request.CompanyId!.Value,
            Code = request.Code!.Trim(),
            IsActive = true,
            Source = "tenant",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(row, ComplianceObligationAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await ComplianceCompanies.ExistsAsync(db, row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [ComplianceErrors.CompanyRequired] });
        }

        if (await CodeTakenAsync(row.CompanyId, row.Code, null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [ComplianceErrors.CodeTaken] });
        }

        var failure = await FillAsync(row, request, now, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        db.Add(row);
        await GenerateForAsync(row, now, cancellationToken).ConfigureAwait(false);
        return await SaveObligationAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateObligationAsync(Guid id, ObligationWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await db.Set<ComplianceObligation>().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ComplianceObligationAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }

        var errors = Check(request, isNew: false);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var failure = await FillAsync(row, request, now, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            db.ChangeTracker.Clear();
            return failure;
        }

        row.Source = row.Source == "pack" ? "pack" : "tenant"; // a customer's change of a pack's obligation keeps its origin; the pack installer sees it as changed (POL-06)
        EmploymentApplier.Bump(row, now, actor.UserId);
        await GenerateForAsync(row, now, cancellationToken).ConfigureAwait(false);
        return await SaveObligationAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RetireObligationAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsDelete, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ComplianceObligation>().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ComplianceObligationAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        if (row.IsActive)
        {
            row.IsActive = false;
            EmploymentApplier.Bump(row, now, actor.UserId);
            var untouched = await db.Set<ComplianceTask>().Where(t => t.ObligationId == id && t.Status == ComplianceStatuses.Upcoming && t.ReminderStage == null).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var task in untouched)
            {
                task.Status = ComplianceStatuses.NotApplicable;
                task.Note = "obligation retired";
                task.ClosedBy = actor.UserId;
                EmploymentApplier.Bump(task, now, actor.UserId);
            }
        }

        return await SaveObligationAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> GenerateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.ObligationsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ComplianceObligation>().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ComplianceObligationAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var made = await GenerateForAsync(row, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // another writer made the same period first: nothing is lost
            return PeopleResult.Conflict(Concurrency);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { made });
    }

    // ------------------------------------------------------------------ tasks

    public async Task<PeopleResult> TasksAsync(ComplianceTaskQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TasksRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await VisibleTasksAsync(query.Mine, cancellationToken).ConfigureAwait(false);
        if (query.CompanyId is { } company)
        {
            q = q.Where(t => t.CompanyId == company);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(t => t.Status == query.Status);
        }

        if (query.ObligationId is { } obligation)
        {
            q = q.Where(t => t.ObligationId == obligation);
        }

        if (query.From is { } from)
        {
            q = q.Where(t => t.DueDate >= from);
        }

        if (query.To is { } to)
        {
            q = q.Where(t => t.DueDate <= to);
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var size = Math.Clamp(query.PageSize, 1, PageLimit);
        var rows = await q.OrderBy(t => t.DueDate).ThenBy(t => t.CompanyId).ThenBy(t => t.PeriodLabel).ThenBy(t => t.Id).Skip((Math.Max(query.Page, 1) - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, items = await TaskViewsAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> FileAsync(Guid taskId, TaskFileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var load = await LoadOpenAsync(taskId, request.RowVersion, cancellationToken).ConfigureAwait(false);
        if (load.Failure is not null)
        {
            return load.Failure;
        }

        var task = load.Task!;
        var note = request.Note?.Trim();
        var errors = new Dictionary<string, string[]>();
        if (request.FileId is not { } fileId || fileId == Guid.Empty)
        {
            errors["fileId"] = [ComplianceErrors.ProofRequired];
        }

        if (note is { Length: > ComplianceRules.MostNote })
        {
            errors["note"] = ["errors.data.invalid_request"];
        }

        var today = await applier.TodayAsync(task.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var filedOn = request.FiledOn ?? today;
        if (filedOn > today)
        {
            errors["filedOn"] = [ComplianceErrors.FiledOnInvalid];
        }

        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        var proof = (await recordFiles.CurrentDetailsAsync(ComplianceEvents.OwnerType, task.Id, null, cancellationToken).ConfigureAwait(false)).FirstOrDefault(f => f.Id == request.FileId);
        if (proof is not { Status: FileStatuses.Clean })
        {
            db.ChangeTracker.Clear();
            return proof is null ? PeopleResult.Fields(new Dictionary<string, string[]> { ["fileId"] = [ComplianceErrors.ProofRequired] }) : PeopleResult.Conflict(ComplianceErrors.ProofNotClean);
        }

        var now = clock.UtcNow;
        task.Status = ComplianceStatuses.Filed;
        task.FiledOn = filedOn;
        task.EvidenceFileId = proof.Id;
        task.ClosedBy = actor.UserId;
        task.Note = string.IsNullOrEmpty(note) ? task.Note : note;
        EmploymentApplier.Bump(task, now, actor.UserId);
        return await SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> NotApplicableAsync(Guid taskId, TaskReasonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > ComplianceRules.MostNote)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ComplianceErrors.ReasonRequired] });
        }

        var load = await LoadOpenAsync(taskId, request.RowVersion, cancellationToken).ConfigureAwait(false);
        if (load.Failure is not null)
        {
            return load.Failure;
        }

        var task = load.Task!;
        task.Status = ComplianceStatuses.NotApplicable;
        task.Note = reason;
        task.ClosedBy = actor.UserId;
        EmploymentApplier.Bump(task, clock.UtcNow, actor.UserId);
        return await SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AssignAsync(Guid taskId, TaskAssignRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var load = await LoadOpenAsync(taskId, request.RowVersion, cancellationToken).ConfigureAwait(false);
        if (load.Failure is not null)
        {
            return load.Failure;
        }

        var task = load.Task!;
        if (request.OwnerUserId is { } owner)
        {
            // The person must be a user of this customer: the kernel's role directory knows who is active (a holder of any role of the company, or the task's owner role).
            var obligation = await db.Set<ComplianceObligation>().AsNoTracking().FirstAsync(o => o.Id == task.ObligationId, cancellationToken).ConfigureAwait(false);
            var holders = obligation.OwnerRoleId is { } role ? await roles.HoldersAsync(role, task.CompanyId, clock.UtcNow, null, cancellationToken).ConfigureAwait(false) : [];
            if (!holders.Contains(owner))
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["ownerUserId"] = [ComplianceErrors.OwnerUnknown] });
            }
        }

        task.OwnerUserId = request.OwnerUserId;
        EmploymentApplier.Bump(task, clock.UtcNow, actor.UserId);
        return await SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SummaryAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TasksRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = (await VisibleTasksAsync(false, cancellationToken).ConfigureAwait(false)).Where(t => t.Status == ComplianceStatuses.Upcoming || t.Status == ComplianceStatuses.Due || t.Status == ComplianceStatuses.Overdue);
        if (companyId is { } company)
        {
            q = q.Where(t => t.CompanyId == company);
        }

        var open = await q.Select(t => new { t.CompanyId, t.DueDate, t.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var todays = new Dictionary<Guid, DateOnly>();
        foreach (var id in open.Select(t => t.CompanyId).Distinct())
        {
            todays[id] = await applier.TodayAsync(id, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }

        var overdue = open.Count(t => t.DueDate < todays[t.CompanyId]);
        var dueSoon = open.Count(t => t.Status == ComplianceStatuses.Due && t.DueDate >= todays[t.CompanyId]);
        return new PeopleResult(PeopleOutcome.Done, Body: new { open = open.Count, dueSoon, overdue });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// The tasks the caller may read: by data scope, or, when <paramref name="mine"/>, only the ones asked of them: given to them, or ownerless ones of an obligation whose owner role they hold
    /// for the task's company (whoever is asked to act may see what they are asked, whatever their data scope).
    /// </summary>
    private async Task<IQueryable<ComplianceTask>> VisibleTasksAsync(bool mine, CancellationToken cancellationToken)
    {
        if (!mine)
        {
            return await scope.ApplyAsync(db.Set<ComplianceTask>().AsNoTracking(), ComplianceTaskAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        }

        var me = actor.UserId;
        var obligations = await ComplianceAsked.ObligationsAsync(db, roles, actor.UserId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return db.Set<ComplianceTask>().AsNoTracking().Where(t => t.OwnerUserId == me || (t.OwnerUserId == null && obligations.Contains(t.ObligationId)));
    }

    private async Task<(ComplianceTask? Task, PeopleResult? Failure)> LoadOpenAsync(Guid taskId, long? rowVersion, CancellationToken cancellationToken)
    {
        // Whoever is asked to act may close the task with the right to read tasks alone (G1 line B98): HR names the person or their role, and nobody else has to.
        var updates = await permissions.HasPermissionAsync(CompliancePermissions.TasksUpdate, cancellationToken).ConfigureAwait(false);
        if (!updates && !await permissions.HasPermissionAsync(CompliancePermissions.TasksRead, cancellationToken).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        if (rowVersion is not { } expected)
        {
            return (null, PeopleResult.Invalid(PersonService.RowVersionRequired));
        }

        var task = await db.Set<ComplianceTask>().FirstOrDefaultAsync(t => t.Id == taskId, cancellationToken).ConfigureAwait(false);
        if (task is null || !((updates && await scope.AllowsAsync(task, ComplianceTaskAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
            || await ComplianceAsked.IsAskedAsync(db, roles, task, actor.UserId, clock.UtcNow, cancellationToken).ConfigureAwait(false)))
        {
            db.ChangeTracker.Clear();
            return (null, updates ? PeopleResult.NotFound : PeopleResult.Forbidden()); // whoever only reads is told so for every task, whether it exists or not
        }

        if (task.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(Concurrency));
        }

        if (!ComplianceStatuses.IsOpen(task.Status))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(ComplianceErrors.NotOpen));
        }

        return (task, null);
    }

    private async Task<int> GenerateForAsync(ComplianceObligation row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var ahead = (await settings.GetAsync(HrmSettingKeys.HrmCplAheadDays, new SettingContext(row.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        return await ComplianceTaskGenerator.GenerateAsync(db, row, today, ahead.ValueKind == JsonValueKind.Number ? ahead.GetInt32() : 90, now, actor.UserId, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, string[]> Check(ObligationWrite r, bool isNew)
    {
        var errors = new Dictionary<string, string[]>();
        if (isNew && (string.IsNullOrWhiteSpace(r.Code) || r.Code.Trim().Length > 40 || r.Code.Trim() != r.Code || !System.Text.RegularExpressions.Regex.IsMatch(r.Code, "^[A-Za-z0-9_.-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))))
        {
            errors["code"] = [ComplianceErrors.CodeRequired];
        }

        if (r.Name is null || !r.Name.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || r.Name.Values.Any(v => v.Length > 200))
        {
            errors["name"] = [ComplianceErrors.NameRequired];
        }

        if (string.IsNullOrWhiteSpace(r.Authority) || r.Authority.Trim().Length > 200)
        {
            errors["authority"] = [ComplianceErrors.AuthorityRequired];
        }

        if (r.Recurrence is not { } rec || ComplianceRules.ParseRecurrence(rec).Error is not null)
        {
            errors["recurrence"] = [ComplianceErrors.RecurrenceInvalid];
        }

        if (ComplianceRules.ParseLeads(r.LeadDays).Error is { } leadError)
        {
            errors["leadDays"] = [leadError];
        }

        if (r.StartsOn is { } s && r.EndsOn is { } e && e < s)
        {
            errors["endsOn"] = [ComplianceErrors.DatesOrder];
        }

        if (r.TemplateCode is { Length: > 40 } || r.Description is { Length: > 1000 })
        {
            errors["templateCode"] = ["errors.data.invalid_request"];
        }

        return errors;
    }

    private async Task<PeopleResult?> FillAsync(ComplianceObligation row, ObligationWrite r, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (r.OwnerRoleId is { } role && await roles.CodeOfActiveAsync(role, null, cancellationToken).ConfigureAwait(false) is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["ownerRoleId"] = [ComplianceErrors.RoleUnknown] });
        }

        var templateCode = string.IsNullOrWhiteSpace(r.TemplateCode) ? null : r.TemplateCode.Trim();
        if (templateCode is not null && !await db.Set<StatutoryReturnTemplate>().AsNoTracking().AnyAsync(t => t.CompanyId == row.CompanyId && t.IsActive && EF.Functions.ILike(t.Code, ComplianceRules.Like(templateCode)), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["templateCode"] = [ComplianceErrors.TemplateUnknown] });
        }

        var recurrence = ComplianceRules.ParseRecurrence(r.Recurrence!.Value).Value!;
        row.NameI18n = JsonSerializer.SerializeToDocument(r.Name!.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value.Trim()));
        row.Authority = r.Authority!.Trim();
        row.Recurrence = JsonSerializer.SerializeToDocument(ComplianceRules.ToJson(recurrence));
        var leads = ComplianceRules.ParseLeads(r.LeadDays).Value!;
        row.LeadDays = leads.Count == 0 ? null : JsonSerializer.SerializeToDocument(leads);
        row.OwnerRoleId = r.OwnerRoleId;
        row.TemplateCode = templateCode;
        row.StartsOn = r.StartsOn;
        row.EndsOn = r.EndsOn;
        row.Description = string.IsNullOrWhiteSpace(r.Description) ? null : r.Description.Trim();
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
        return null;
    }

    private async Task<bool> CodeTakenAsync(Guid companyId, string code, Guid? except, CancellationToken cancellationToken) =>
        await db.Set<ComplianceObligation>().AsNoTracking().AnyAsync(o => o.CompanyId == companyId && EF.Functions.ILike(o.Code, ComplianceRules.Like(code)) && o.Id != except, cancellationToken).ConfigureAwait(false);

    private async Task<PeopleResult> SaveObligationAsync(ComplianceObligation row, PeopleOutcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }

        var id = row.Id;
        db.ChangeTracker.Clear();
        var fresh = await db.Set<ComplianceObligation>().AsNoTracking().FirstAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(outcome, Body: (await ObligationViewsAsync([fresh], cancellationToken).ConfigureAwait(false))[0]);
    }

    private async Task<PeopleResult> SaveTaskAsync(ComplianceTask task, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }

        var id = task.Id;
        db.ChangeTracker.Clear();
        var fresh = await db.Set<ComplianceTask>().AsNoTracking().FirstAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: (await TaskViewsAsync([fresh], cancellationToken).ConfigureAwait(false))[0]);
    }

    private async Task<List<object>> ObligationViewsAsync(IReadOnlyList<ComplianceObligation> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(o => o.Id).ToList();
        var counts = await db.Set<ComplianceTask>().AsNoTracking().Where(t => ids.Contains(t.ObligationId) && (t.Status == ComplianceStatuses.Upcoming || t.Status == ComplianceStatuses.Due || t.Status == ComplianceStatuses.Overdue))
            .GroupBy(t => t.ObligationId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.N, cancellationToken).ConfigureAwait(false);
        var roleCodes = new Dictionary<Guid, string?>();
        foreach (var role in rows.Where(o => o.OwnerRoleId is not null).Select(o => o.OwnerRoleId!.Value).Distinct())
        {
            roleCodes[role] = await roles.CodeOfActiveAsync(role, null, cancellationToken).ConfigureAwait(false);
        }

        return [.. rows.Select(o => (object)new
        {
            o.Id,
            o.CompanyId,
            o.Code,
            name = Names(o.NameI18n),
            o.Authority,
            recurrence = o.Recurrence.RootElement.Clone(),
            leadDays = ComplianceTaskGenerator.LeadsOf(o),
            o.OwnerRoleId,
            ownerRoleCode = o.OwnerRoleId is { } r ? roleCodes.GetValueOrDefault(r) : null,
            o.TemplateCode,
            o.StartsOn,
            o.EndsOn,
            o.Description,
            source = o.Source ?? "tenant",
            o.IsActive,
            openTasks = counts.GetValueOrDefault(o.Id),
            o.RowVersion,
        })];
    }

    private async Task<List<object>> TaskViewsAsync(IReadOnlyList<ComplianceTask> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(t => t.ObligationId).Distinct().ToList();
        var taskIds = rows.Select(t => t.Id).ToList();
        var obligations = await db.Set<ComplianceObligation>().AsNoTracking().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, cancellationToken).ConfigureAwait(false);
        var todays = new Dictionary<Guid, DateOnly>();
        foreach (var company in rows.Select(t => t.CompanyId).Distinct())
        {
            todays[company] = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }

        // Who may act: the right to change tasks within its reach, or being asked (G1 line B98); the page offers what the server would accept.
        var changing = await permissions.HasPermissionAsync(CompliancePermissions.TasksUpdate, cancellationToken).ConfigureAwait(false)
            ? (await (await scope.ApplyAsync(db.Set<ComplianceTask>().AsNoTracking(), ComplianceTaskAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
                .Where(t => taskIds.Contains(t.Id)).Select(t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet()
            : [];
        var held = await ComplianceAsked.ObligationsAsync(db, roles, actor.UserId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(t =>
        {
            var o = obligations[t.ObligationId];
            var today = todays[t.CompanyId];
            var effective = ComplianceStatuses.IsOpen(t.Status) ? ComplianceRules.StatusOn(t.DueDate, today, ComplianceTaskGenerator.LeadsOf(o)) : t.Status;
            return (object)new
            {
                t.Id,
                t.CompanyId,
                t.ObligationId,
                obligationCode = o.Code,
                obligationName = Names(o.NameI18n),
                o.Authority,
                o.OwnerRoleId,
                t.PeriodLabel,
                t.PeriodStart,
                t.PeriodEnd,
                t.DueDate,
                t.Status,
                effectiveStatus = effective,
                daysToDue = t.DueDate.DayNumber - today.DayNumber,
                t.OwnerUserId,
                t.FiledOn,
                t.EvidenceFileId,
                t.Note,
                o.TemplateCode,
                mayAct = ComplianceStatuses.IsOpen(t.Status) && (changing.Contains(t.Id) || t.OwnerUserId == actor.UserId || (t.OwnerUserId is null && held.Contains(t.ObligationId))),
                t.RowVersion,
            };
        })];
    }

    internal static Dictionary<string, string> Names(JsonDocument? json) =>
        json is { RootElement.ValueKind: JsonValueKind.Object } ? json.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) : [];
}
