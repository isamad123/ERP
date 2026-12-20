using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Talent;

internal sealed partial class TalentService
{
    private static readonly string[] ItemKinds = ["objective", "milestone", "review"];

    // ------------------------------------------------------------------ improvement plans (FR-HRM-PRF-08)

    private async Task<bool> MayManagePlanAsync(ImprovementPlan plan, string action, CancellationToken ct) =>
        await scope.AllowsAsync(plan, ImprovementPlanAccess.Scope, action, Source, ct).ConfigureAwait(false);

    public async Task<PeopleResult> DraftPlanAsync(ImprovementPlanInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.PlansManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = Trimmed(input.Reason);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.EmploymentId is null)
        {
            errors["employmentId"] = ["errors.data.required"];
        }

        if (reason is null)
        {
            errors["reason"] = [TalentRules.TextRequired];
        }
        else if (reason.Length > TalentRules.MaxText)
        {
            errors["reason"] = [TalentRules.TextTooLong];
        }

        if (input.StartDate is null || input.EndDate is null)
        {
            errors["startDate"] = ["errors.data.required"];
        }
        else if (input.EndDate < input.StartDate)
        {
            errors["endDate"] = [TalentRules.BadDates];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var subject = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.EmploymentId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var plan = new ImprovementPlan
        {
            Id = Guid.CreateVersion7(now), CompanyId = subject.CompanyId, EmploymentId = subject.Id, OwnerEmploymentId = input.OwnerEmploymentId, Reason = reason!, StartDate = input.StartDate!.Value, EndDate = input.EndDate!.Value,
            Status = "draft", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        if (!await MayManagePlanAsync(plan, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // Nobody drafts a plan about themself.
        if (await IsMineAsync(subject.Id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TalentRules.PlanSelf);
        }

        if (input.OwnerEmploymentId is { } owner && !await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == owner && e.CompanyId == subject.CompanyId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["ownerEmploymentId"] = ["errors.data.not_found"] });
        }

        db.Add(plan);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { planId = plan.Id });
    }

    private async Task<(ImprovementPlan? Plan, PeopleResult? Refusal)> LoadPlanAsync(Guid planId, string permission, string action, CancellationToken ct)
    {
        if (!await Has(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var plan = await db.Set<ImprovementPlan>().FirstOrDefaultAsync(p => p.Id == planId, ct).ConfigureAwait(false);
        if (plan is null || !await MayManagePlanAsync(plan, action, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        // The person a plan is about never works on it: not as manager, not as HR.
        return await IsMineAsync(plan.EmploymentId, ct).ConfigureAwait(false) ? (null, PeopleResult.Forbidden(TalentRules.PlanSelf)) : (plan, null);
    }

    public async Task<PeopleResult> AddPlanItemAsync(Guid planId, PlanItemInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var title = Trimmed(input.Title);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.Kind is null || !ItemKinds.Contains(input.Kind))
        {
            errors["kind"] = ["errors.data.invalid_value"];
        }

        if (title is null)
        {
            errors["title"] = [TalentRules.TextRequired];
        }
        else if (title.Length > TalentRules.MaxText)
        {
            errors["title"] = [TalentRules.TextTooLong];
        }

        if (input.DueDate is null)
        {
            errors["dueDate"] = ["errors.data.required"];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(null, async () =>
        {
            var (plan, refusal) = await LoadPlanAsync(planId, TalentPermissions.PlansManage, "manage", cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                return refusal!;
            }

            if (plan.Status is not ("draft" or "active"))
            {
                return PeopleResult.Conflict(TalentRules.PlanWrongState);
            }

            if (input.DueDate < plan.StartDate || input.DueDate > plan.EndDate)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["dueDate"] = [TalentRules.BadDates] });
            }

            var now = clock.UtcNow;
            var item = new ImprovementPlanItem
            {
                Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, PlanId = plan.Id, EmploymentId = plan.EmploymentId, Kind = input.Kind!, Title = title!, DueDate = input.DueDate!.Value,
                Status = "open", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Add(item);
            return new PeopleResult(PeopleOutcome.Created, Body: new { itemId = item.Id });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ActivatePlanAsync(Guid planId, CancellationToken cancellationToken) =>
        await InTransactionAsync(null, async () =>
        {
            var (plan, refusal) = await LoadPlanAsync(planId, TalentPermissions.PlansOversee, "oversee", cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                return refusal!;
            }

            if (plan.Status != "draft")
            {
                return PeopleResult.Conflict(TalentRules.PlanWrongState);
            }

            if (!await db.Set<ImprovementPlanItem>().AnyAsync(i => i.PlanId == plan.Id && i.Kind == "objective", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict("errors.hrm.talent.plan_needs_objective");
            }

            var now = clock.UtcNow;
            plan.Status = "active";
            plan.ActivatedAt = now;
            plan.ActivatedBy = actor.UserId;
            EmploymentApplier.Bump(plan, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId, status = plan.Status });
        }, cancellationToken).ConfigureAwait(false);

    public async Task<PeopleResult> ResultOfItemAsync(Guid itemId, PlanItemResultInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Status is not ("met" or "missed"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = ["errors.data.invalid_value"] });
        }

        var note = Trimmed(input.Note);
        if (note is { Length: > TalentRules.MaxText })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [TalentRules.TextTooLong] });
        }

        return await InTransactionAsync(null, async () =>
        {
            var item = await db.Set<ImprovementPlanItem>().FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            if (item is null)
            {
                return PeopleResult.NotFound;
            }

            var (plan, refusal) = await LoadPlanAsync(item.PlanId, TalentPermissions.PlansManage, "manage", cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                return refusal!;
            }

            if (plan.Status != "active")
            {
                return PeopleResult.Conflict(TalentRules.PlanWrongState);
            }

            item.Status = input.Status;
            item.Note = note;
            EmploymentApplier.Bump(item, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { itemId, status = item.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ClosePlanAsync(Guid planId, PlanOutcomeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Outcome is not ("successful" or "unsuccessful" or "extended"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["outcome"] = ["errors.data.invalid_value"] });
        }

        var note = Trimmed(input.Note);
        if (note is { Length: > TalentRules.MaxText })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [TalentRules.TextTooLong] });
        }

        return await InTransactionAsync(null, async () =>
        {
            var (plan, refusal) = await LoadPlanAsync(planId, TalentPermissions.PlansOversee, "oversee", cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                return refusal!;
            }

            if (plan.Status != "active")
            {
                return PeopleResult.Conflict(TalentRules.PlanWrongState);
            }

            var now = clock.UtcNow;
            if (input.Outcome == "extended")
            {
                // An extension moves the end date and keeps the plan running; the plan is never closed by it.
                if (input.NewEndDate is not { } end || end <= plan.EndDate)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["newEndDate"] = [TalentRules.BadDates] });
                }

                plan.EndDate = end;
                plan.OutcomeNote = note;
                EmploymentApplier.Bump(plan, now, actor.UserId);
                return new PeopleResult(PeopleOutcome.Done, Body: new { planId, status = plan.Status, endDate = plan.EndDate });
            }

            var open = await db.Set<ImprovementPlanItem>().AsNoTracking().Where(i => i.PlanId == plan.Id).Select(i => new { i.Kind, i.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (!TalentRules.CanComplete(open.Select(i => (i.Kind, i.Status))))
            {
                return PeopleResult.Conflict("errors.hrm.talent.plan_items_open");
            }

            plan.Status = "completed";
            plan.Outcome = input.Outcome;
            plan.OutcomeNote = note;
            EmploymentApplier.Bump(plan, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId, status = plan.Status, outcome = plan.Outcome });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelPlanAsync(Guid planId, CancellationToken cancellationToken) =>
        await InTransactionAsync(null, async () =>
        {
            var (plan, refusal) = await LoadPlanAsync(planId, TalentPermissions.PlansOversee, "oversee", cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                return refusal!;
            }

            if (plan.Status is not ("draft" or "active"))
            {
                return PeopleResult.Conflict(TalentRules.PlanWrongState);
            }

            plan.Status = "cancelled";
            EmploymentApplier.Bump(plan, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { planId, status = plan.Status });
        }, cancellationToken).ConfigureAwait(false);

    private async Task<object> PlanViewsAsync(IReadOnlyList<ImprovementPlan> plans, bool includeNotes, CancellationToken ct)
    {
        var ids = plans.Select(p => p.Id).ToList();
        var items = (await db.Set<ImprovementPlanItem>().AsNoTracking().Where(i => ids.Contains(i.PlanId)).OrderBy(i => i.DueDate).ThenBy(i => i.Id).ToListAsync(ct).ConfigureAwait(false)).ToLookup(i => i.PlanId);
        var people = await PeopleAsync(plans.SelectMany(p => new[] { p.EmploymentId, p.OwnerEmploymentId ?? p.EmploymentId }).Distinct().ToList(), ct).ConfigureAwait(false);
        return plans.Select(p => new
        {
            id = p.Id, status = p.Status, startDate = p.StartDate, endDate = p.EndDate, reason = p.Reason, outcome = p.Outcome, outcomeNote = includeNotes ? p.OutcomeNote : null, activatedAt = p.ActivatedAt,
            employee = new { employmentId = p.EmploymentId, employeeNo = people.GetValueOrDefault(p.EmploymentId)?.No, name = people.GetValueOrDefault(p.EmploymentId)?.Name },
            owner = p.OwnerEmploymentId is { } o ? new { employmentId = o, employeeNo = people.GetValueOrDefault(o)?.No, name = people.GetValueOrDefault(o)?.Name } : null,
            items = items[p.Id].Select(i => new { id = i.Id, kind = i.Kind, title = i.Title, dueDate = i.DueDate, status = i.Status, note = i.Note }).ToList(),
        }).ToList();
    }

    public async Task<PeopleResult> PlansAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var oversee = await Has(TalentPermissions.PlansOversee, cancellationToken).ConfigureAwait(false);
        if (!oversee && !await Has(TalentPermissions.PlansManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var query = db.Set<ImprovementPlan>().AsNoTracking().Where(p => !mine.Contains(p.EmploymentId) && (employmentId == null || p.EmploymentId == employmentId));
        query = await scope.ApplyAsync(query, ImprovementPlanAccess.Scope, oversee ? "oversee" : "manage", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await PlanViewsAsync(rows, true, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> MyPlansAsync(CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.PlansReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // A draft is the manager's and HR's working copy: the person reads a plan once it is active.
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<ImprovementPlan>().AsNoTracking().Where(p => mine.Contains(p.EmploymentId) && (p.Status == "active" || p.Status == "completed")).OrderByDescending(p => p.CreatedAt).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await PlanViewsAsync(rows, true, cancellationToken).ConfigureAwait(false) });
    }
}
