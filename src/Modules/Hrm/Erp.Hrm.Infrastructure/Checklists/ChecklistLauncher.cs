using System.Data.Common;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>What making a checklist came to: the checklist, or the error key (<c>NoTemplate</c> is not an error when a hire finds no matching template).</summary>
internal sealed record LaunchResult(Checklist? Checklist, string? Error);

/// <summary>
/// Makes a checklist from a template (slice S1.25a Build item 2; FR-HRM-ONB-01, ONB-04). The template is the one chosen, else the first (by order, then code) whose applies rule matches the employee on the
/// date, an empty rule matching everyone (ruling Q2). The items are copied (title, owner, due date, clearance flag), so a later change of the template never touches a checklist; owners are resolved as
/// Q3 says: the line manager and the employee by user, the role kinds left in the queue of the item's role (first to claim takes it). One notification goes to each owner or role. It runs in the caller's
/// context and transaction: the hire consumer, the HR start endpoint and (S1.25b) the separation acceptance. A checklist is never re-created: one onboarding per employment, one offboarding per separation. The checklist row is saved before its items (the caller holds the transaction); the items and events are saved by the caller.
/// </summary>
internal sealed class ChecklistLauncher(HrmDbContext db, EmploymentApplier applier, IRoleDirectory roles, IOrgStructure org)
{
    public async Task<LaunchResult> LaunchAsync(Employment employment, string kind, Guid? templateId, Guid? separationId, DateOnly anchor, DateOnly today, DateTimeOffset now, Guid actor, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(employment);
        if (kind == ChecklistStatuses.Offboarding && separationId is null)
        {
            return new LaunchResult(null, ChecklistErrors.SeparationRequired);
        }

        var taken = kind == ChecklistStatuses.Onboarding
            ? await db.Set<Checklist>().AnyAsync(c => c.EmploymentId == employment.Id && c.Kind == kind && c.Status != ChecklistStatuses.Cancelled, cancellationToken).ConfigureAwait(false)
            : await db.Set<Checklist>().AnyAsync(c => c.SeparationId == separationId && c.Status != ChecklistStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
        if (taken)
        {
            return new LaunchResult(null, ChecklistErrors.AlreadyStarted);
        }

        var template = templateId is { } chosen
            ? await db.Set<ChecklistTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == chosen && !t.IsDeleted, cancellationToken).ConfigureAwait(false)
            : await FirstMatchAsync(employment, kind, today, cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            return new LaunchResult(null, templateId is null ? ChecklistErrors.NoTemplate : ChecklistErrors.TemplateUnknown);
        }

        if (template.CompanyId != employment.CompanyId || !template.IsActive)
        {
            return new LaunchResult(null, ChecklistErrors.TemplateUnknown);
        }

        if (template.Kind != kind)
        {
            return new LaunchResult(null, ChecklistErrors.TemplateKind);
        }

        var templateItems = await db.Set<ChecklistTemplateItem>().AsNoTracking().Where(i => i.TemplateId == template.Id && i.RetiredAt == null).OrderBy(i => i.Seq).ThenBy(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var checklist = new Checklist
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            TemplateId = template.Id,
            Kind = kind,
            SeparationId = separationId,
            AnchorDate = anchor,
            Status = ChecklistStatuses.Open,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
            RowVersion = 1,
        };
        db.Add(checklist);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the checklist row first: its items' foreign key needs it (the caller's transaction keeps both or neither)

        var manager = templateItems.Any(i => i.OwnerKind == ChecklistOwnerKinds.Manager) ? await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, cancellationToken).ConfigureAwait(false) : null;
        var groups = new Dictionary<(Guid? User, Guid? Role), int>();
        foreach (var t in templateItems)
        {
            Guid? owner = t.OwnerKind switch
            {
                ChecklistOwnerKinds.Manager => manager,
                ChecklistOwnerKinds.Employee => employment.UserRef,
                _ => null,
            };
            db.Add(new ChecklistItem
            {
                Id = Guid.CreateVersion7(now),
                ChecklistId = checklist.Id,
                TemplateItemId = t.Id,
                Seq = t.Seq,
                TitleI18n = ChecklistTemplateService.TextOf(ChecklistTemplateService.TextFrom(t.TitleI18n)),
                OwnerKind = t.OwnerKind,
                OwnerRoleId = ChecklistOwnerKinds.RoleKinds.Contains(t.OwnerKind) ? t.OwnerRoleId : null,
                OwnerUserId = owner,
                DueDate = ChecklistRules.DueDate(anchor, t.DueOffsetDays),
                IsClearance = t.IsClearance,
                ActionKind = t.ActionKind,
                ActionRef = t.ActionRef,
                Status = ChecklistStatuses.Pending,
                CreatedAt = now,
                CreatedBy = actor,
                UpdatedAt = now,
                UpdatedBy = actor,
                RowVersion = 1,
            });
            var key = (owner, ChecklistOwnerKinds.RoleKinds.Contains(t.OwnerKind) ? t.OwnerRoleId : null);
            if (key.Item1 is not null || key.Item2 is not null)
            {
                groups[key] = groups.GetValueOrDefault(key) + 1;
            }
        }

        foreach (var ((user, role), count) in groups)
        {
            var codes = role is { } r && await roles.CodeOfActiveAsync(r, transaction, cancellationToken).ConfigureAwait(false) is { } code ? new[] { code.ToLowerInvariant() } : [];
            if (user is null && codes.Length == 0)
            {
                continue;
            }

            applier.RaiseFor(ChecklistEvents.TaskAssigned, ChecklistEvents.AggregateType, checklist.Id, now, actor, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["checklist_id"] = checklist.Id,
                ["employment_id"] = employment.Id,
                ["company_id"] = employment.CompanyId,
                ["employee_no"] = employment.EmployeeNo,
                ["checklist_kind"] = kind,
                ["owner_user_id"] = user,
                ["role_codes"] = codes,
                ["task_count"] = count,
                ["link"] = "/me/tasks",
            });
        }

        return new LaunchResult(checklist, null);
    }

    /// <summary>The first active template (by order, then code) of the company and kind whose rule the employee meets on the date; null when none does.</summary>
    internal async Task<ChecklistTemplate?> FirstMatchAsync(Employment employment, string kind, DateOnly today, CancellationToken cancellationToken)
    {
        var templates = await db.Set<ChecklistTemplate>().AsNoTracking()
            .Where(t => t.CompanyId == employment.CompanyId && t.Kind == kind && t.IsActive && !t.IsDeleted)
            .OrderBy(t => t.Seq == null).ThenBy(t => t.Seq).ThenBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (templates.Count == 0)
        {
            return null;
        }

        var who = await PolicyAttributeReader.OneAsync(db, employment.Id, today, cancellationToken).ConfigureAwait(false);
        if (who is null)
        {
            return null;
        }

        var rules = templates.Select(t => (Template: t, Rule: PolicyRules.Parse(t.AppliesRule.RootElement, PolicyRules.Attributes).Rule)).Where(r => r.Rule is not null).ToList();
        var roots = rules.SelectMany(r => PolicyRules.SubtreeRoots(r.Rule!)).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, today, cancellationToken).ConfigureAwait(false);
        return rules.FirstOrDefault(r => PolicyRules.Evaluate(r.Rule!, who, subtrees).Met).Template;
    }
}
