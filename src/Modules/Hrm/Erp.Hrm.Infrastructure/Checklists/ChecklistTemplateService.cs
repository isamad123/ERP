using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Identity;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// Checklist templates (slice S1.25a Build item 1; FR-HRM-ONB-01, ONB-04): an onboarding or offboarding template per company with an applies rule (a policy assignment rule: employee type,
/// location, branch, grade, unit) and ordered items (two-language title, owner kind, owner role for the kinds that need one, due offset in days from joining or the last working day,
/// clearance flag). Items are replaced as a set on every update; checklists already made keep their own copy (they are never re-created). Templates are never deleted: retiring switches one off.
/// </summary>
internal sealed class ChecklistTemplateService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IRoleDirectory roles) : IChecklistTemplateService
{
    private const int Most = 500;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(string? kind, bool includeInactive, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<ChecklistTemplate>().AsNoTracking().Where(t => !t.IsDeleted), ChecklistTemplateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(kind))
        {
            q = q.Where(t => t.Kind == kind);
        }

        if (!includeInactive)
        {
            q = q.Where(t => t.IsActive);
        }

        var rows = await q.OrderBy(t => t.CompanyId).ThenBy(t => t.Kind).ThenBy(t => t.Seq == null).ThenBy(t => t.Seq).ThenBy(t => t.Code).Take(Most).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(t => t.Id).ToList();
        var counts = await db.Set<ChecklistTemplateItem>().AsNoTracking().Where(i => ids.Contains(i.TemplateId) && i.RetiredAt == null).GroupBy(i => i.TemplateId)
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.N, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(t => View(t, null, counts.GetValueOrDefault(t.Id))).ToList(),
            // R-3262 (gap B4): the roles a task can be given to, id and names only, for whoever makes or changes templates: HR may not read the roles themselves.
            roles = await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesCreate, cancellationToken).ConfigureAwait(false)
                || await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesUpdate, cancellationToken).ConfigureAwait(false)
                ? await roles.ActiveAsync(cancellationToken).ConfigureAwait(false) : null,
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ChecklistTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ChecklistTemplateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await ViewWithItemsAsync(row, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> CreateAsync(TemplateWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = ChecklistRules.CheckTemplate(request, isNew: true);
        if (request.CompanyId is not { } companyId || companyId == Guid.Empty)
        {
            errors["companyId"] = [ChecklistErrors.CompanyRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var code = request.Code!.Trim();
        var row = new ChecklistTemplate
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = request.CompanyId!.Value,
            Code = code,
            Kind = request.Kind!,
            IsActive = true,
        };
        Stamp(row, now, isNew: true);
        if (!await scope.AllowsAsync(row, ChecklistTemplateAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var like = code.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal); // a code is matched whole, whatever its characters
        if (await db.Set<ChecklistTemplate>().AnyAsync(t => t.CompanyId == row.CompanyId && t.Kind == row.Kind && EF.Functions.ILike(t.Code, like), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [ChecklistErrors.CodeTaken] });
        }

        var failure = await FillAsync(row, request, now, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        db.Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, request, now, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, TemplateWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await db.Set<ChecklistTemplate>().FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ChecklistTemplateAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        // The kind and code of a template never change (checklists name the template).
        var errors = ChecklistRules.CheckTemplate(request with { Kind = row.Kind }, isNew: false);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var failure = await FillAsync(row, request with { Kind = row.Kind }, now, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            db.ChangeTracker.Clear();
            return failure;
        }

        row.RowVersion++;
        Stamp(row, now, isNew: false);
        return await SaveAsync(row, PeopleOutcome.Done, request, now, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ChecklistPermissions.TemplatesDelete, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ChecklistTemplate>().FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ChecklistTemplateAccess.Scope, "delete", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        row.IsActive = false;
        row.RowVersion++;
        Stamp(row, clock.UtcNow, isNew: false);
        return await SaveAsync(row, PeopleOutcome.Done, null, clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private void Stamp(ChecklistTemplate row, DateTimeOffset now, bool isNew)
    {
        if (isNew)
        {
            row.CreatedAt = now;
            row.CreatedBy = actor.UserId;
            row.RowVersion = 1;
        }

        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
    }

    /// <summary>Writes name, rule, order and the item set into the template (roles checked through the kernel).</summary>
    private async Task<PeopleResult?> FillAsync(ChecklistTemplate row, TemplateWrite request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var items = request.Items ?? [];
        foreach (var roleId in items.Where(i => i.OwnerRoleId is not null).Select(i => i.OwnerRoleId!.Value).Distinct())
        {
            var code = await roles.CodeOfActiveAsync(roleId, null, cancellationToken).ConfigureAwait(false);
            if (code is null)
            {
                var at = items.Select((i, n) => (i, n)).First(x => x.i.OwnerRoleId == roleId).n;
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["items[" + at.ToString(System.Globalization.CultureInfo.InvariantCulture) + "].ownerRoleId"] = [ChecklistErrors.RoleUnknown] });
            }
        }

        row.NameI18n = TextOf(request.Name!);
        row.AppliesRule = JsonDocument.Parse(request.AppliesRule.GetRawText());
        row.Seq = request.Seq;
        return null;
    }

    /// <summary>
    /// Writes the item set of a template (the template row is saved first: the items' foreign key needs it): items sent with an existing id are changed in place, the others are new, and an existing
    /// item left out is deleted, or retired when checklists already made refer to it (they keep their own copy, and the item is left out of new ones).
    /// </summary>
    private async Task ReplaceItemsAsync(ChecklistTemplate row, TemplateWrite request, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var items = request.Items ?? [];
        var existing = await db.Set<ChecklistTemplateItem>().Where(i => i.TemplateId == row.Id && i.RetiredAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        var kept = new HashSet<Guid>();
        var seq = 0;
        foreach (var item in items)
        {
            seq = item.Seq ?? seq + 10;
            var current = item.Id is { } id ? existing.FirstOrDefault(e => e.Id == id) : null;
            if (current is null)
            {
                db.Add(new ChecklistTemplateItem
                {
                    Id = Guid.CreateVersion7(now),
                    TemplateId = row.Id,
                    Seq = seq,
                    TitleI18n = TextOf(item.Title!),
                    OwnerKind = item.OwnerKind!,
                    OwnerRoleId = ChecklistOwnerKinds.RoleKinds.Contains(item.OwnerKind!) ? item.OwnerRoleId : null,
                    DueOffsetDays = item.DueOffsetDays,
                    IsClearance = item.IsClearance,
                    ActionKind = string.IsNullOrEmpty(item.ActionKind) ? null : item.ActionKind,
                    ActionRef = string.IsNullOrEmpty(item.ActionKind) || !ChecklistActionKinds.NeedsReference.Contains(item.ActionKind) ? null : item.ActionRef!.Trim(),
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                });
                continue;
            }

            kept.Add(current.Id);
            current.Seq = seq;
            current.TitleI18n = TextOf(item.Title!);
            current.OwnerKind = item.OwnerKind!;
            current.OwnerRoleId = ChecklistOwnerKinds.RoleKinds.Contains(item.OwnerKind!) ? item.OwnerRoleId : null;
            current.DueOffsetDays = item.DueOffsetDays;
            current.IsClearance = item.IsClearance;
            current.ActionKind = string.IsNullOrEmpty(item.ActionKind) ? null : item.ActionKind;
            current.ActionRef = string.IsNullOrEmpty(item.ActionKind) || !ChecklistActionKinds.NeedsReference.Contains(item.ActionKind) ? null : item.ActionRef!.Trim();
            EmploymentApplier.Bump(current, now, actor.UserId);
        }

        var dropped = existing.Where(e => !kept.Contains(e.Id)).ToList();
        var droppedIds = dropped.Select(e => e.Id).ToList();
        var referenced = (await db.Set<ChecklistItem>().AsNoTracking().Where(i => droppedIds.Contains(i.TemplateItemId)).Select(i => i.TemplateItemId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        foreach (var gone in dropped)
        {
            if (referenced.Contains(gone.Id))
            {
                gone.RetiredAt = now;
                EmploymentApplier.Bump(gone, now, actor.UserId);
            }
            else
            {
                db.Remove(gone);
            }
        }
    }

    internal static JsonDocument TextOf(IReadOnlyDictionary<string, string> text) =>
        JsonSerializer.SerializeToDocument(text.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value.Trim(), StringComparer.Ordinal), JsonSerializerOptions.Web);

    internal static Dictionary<string, string> TextFrom(JsonDocument? json) =>
        json is { RootElement.ValueKind: JsonValueKind.Object } ? json.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) : [];

    /// <summary>Saves the template row and then its items (replaced as a set) in one transaction, so a failed item leaves nothing behind.</summary>
    private async Task<PeopleResult> SaveAsync(ChecklistTemplate row, PeopleOutcome outcome, TemplateWrite? items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (items is not null)
            {
                await ReplaceItemsAsync(row, items, now, cancellationToken).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException e) when (outcome == PeopleOutcome.Created && e.InnerException is Npgsql.PostgresException { SqlState: "23503" })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.NotFound; // a company that does not exist
        }
        catch (DbUpdateException) when (outcome == PeopleOutcome.Created)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [ChecklistErrors.CodeTaken] });
        }

        db.ChangeTracker.Clear();
        var fresh = await db.Set<ChecklistTemplate>().AsNoTracking().FirstAsync(t => t.Id == row.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(outcome, Body: await ViewWithItemsAsync(fresh, cancellationToken).ConfigureAwait(false));
    }

    private async Task<TemplateView> ViewWithItemsAsync(ChecklistTemplate row, CancellationToken cancellationToken)
    {
        var items = await db.Set<ChecklistTemplateItem>().AsNoTracking().Where(i => i.TemplateId == row.Id && i.RetiredAt == null).OrderBy(i => i.Seq).ThenBy(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var codes = new Dictionary<Guid, string?>();
        foreach (var roleId in items.Where(i => i.OwnerRoleId is not null).Select(i => i.OwnerRoleId!.Value).Distinct())
        {
            codes[roleId] = await roles.CodeOfActiveAsync(roleId, null, cancellationToken).ConfigureAwait(false);
        }

        var views = items.Select(i => new TemplateItemView(i.Id, i.Seq, TextFrom(i.TitleI18n), i.OwnerKind, i.OwnerRoleId, i.OwnerRoleId is { } r ? codes.GetValueOrDefault(r) : null, i.DueOffsetDays, i.IsClearance, i.ActionKind, i.ActionRef)).ToList();
        return View(row, views, views.Count);
    }

    private static TemplateView View(ChecklistTemplate t, IReadOnlyList<TemplateItemView>? items, int count) =>
        new(t.Id, t.CompanyId, t.Code, TextFrom(t.NameI18n), t.Kind, t.AppliesRule.RootElement.Clone(), t.Seq, t.IsActive, t.RowVersion, items, count);
}
