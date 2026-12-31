using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Performance;

internal sealed partial class PerformanceService
{
    private static readonly string[] OpenForNew = [PerformanceStatus.GoalSetting, PerformanceStatus.InProgress];
    private static readonly string[] OpenForChange = [PerformanceStatus.GoalSetting, PerformanceStatus.InProgress, PerformanceStatus.Reviewing];

    private static bool Waiting(Goal g) => g.WorkflowInstanceId is not null && g.Status == PerformanceStatus.Draft;

    private static object GoalView(Goal g, IReadOnlyDictionary<Guid, Person> people, Dictionary<Guid, Guid>? pendingVersions = null, int children = 0, IReadOnlyDictionary<Guid, OrgRecord>? units = null) => new
    {
        id = g.Id,
        cycleId = g.CycleId,
        ownerEmploymentId = g.OwnerEmploymentId,
        ownerNo = g.OwnerEmploymentId is { } o ? people.GetValueOrDefault(o)?.No : null,
        ownerName = g.OwnerEmploymentId is { } o2 ? people.GetValueOrDefault(o2)?.Name : null,
        orgUnitId = g.OrgUnitId,
        orgUnitName = g.OrgUnitId is { } unit ? units?.GetValueOrDefault(unit)?.Name : null,
        level = g.OwnerEmploymentId is not null ? "person" : g.OrgUnitId is not null ? "unit" : "company",
        parentGoalId = g.ParentGoalId,
        framework = g.Framework,
        title = g.Title,
        description = g.Description,
        weight = g.Weight,
        target = g.Target.RootElement,
        actual = g.Actual?.RootElement,
        dueDate = g.DueDate,
        perspective = g.Perspective,
        versionNo = g.VersionNo ?? 1,
        previousGoalId = g.PreviousGoalId,
        progress = g.ProgressPct,
        status = g.Status,
        waiting = Waiting(g),
        approvedAt = g.ApprovedAt,
        pendingVersionId = pendingVersions is not null && pendingVersions.TryGetValue(g.Id, out var pv) ? (Guid?)pv : null,
        children,
        rowVersion = g.RowVersion,
    };

    private async Task<(ReviewCycle? Cycle, PeopleResult? Failure)> OpenCycleForAsync(Guid? cycleId, string[] statuses, CancellationToken ct)
    {
        if (cycleId is not { } id)
        {
            return (null, PeopleResult.Fields(Single("cycleId", PerformanceRules.Required)));
        }

        var cycle = await db.Set<ReviewCycle>().FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);
        if (cycle is null)
        {
            return (null, PeopleResult.NotFound);
        }

        if (cycle.Status == PerformanceStatus.Closed)
        {
            return (null, PeopleResult.Conflict(PerformanceRules.GoalClosedCycle));
        }

        return statuses.Contains(cycle.Status) ? (cycle, null) : (null, PeopleResult.Conflict(PerformanceRules.CycleNotOpen));
    }

    /// <summary>Where a goal sits (a person, a unit or the company) and whether the caller may write there; the person must be a participant of the cycle.</summary>
    private async Task<(Goal? Template, PeopleResult? Failure)> PlaceAsync(ReviewCycle cycle, Guid? ownerId, Guid? unitId, bool company, CancellationToken ct)
    {
        Goal template;
        if (company)
        {
            if (ownerId is not null || unitId is not null || !await MayManageCycleAsync(cycle.CompanyId, ct).ConfigureAwait(false))
            {
                return (null, ownerId is not null || unitId is not null ? PeopleResult.Fields(Single("ownerEmploymentId", PerformanceRules.OwnerInvalid)) : PeopleResult.Conflict(PerformanceRules.CompanyNeedsHr));
            }

            template = new Goal { CompanyId = cycle.CompanyId };
        }
        else if (unitId is { } unit)
        {
            if (ownerId is not null)
            {
                return (null, PeopleResult.Fields(Single("ownerEmploymentId", PerformanceRules.OwnerInvalid)));
            }

            var found = await org.FindAsync(OrgRecordKind.OrgUnit, [unit], ct).ConfigureAwait(false);
            if (found.Count != 1 || found[0].CompanyId != cycle.CompanyId)
            {
                return (null, PeopleResult.Fields(Single("orgUnitId", PerformanceRules.OwnerInvalid)));
            }

            template = new Goal { CompanyId = cycle.CompanyId, OrgUnitId = unit };
        }
        else
        {
            Employment? employment;
            if (ownerId is { } id && id != Guid.Empty)
            {
                employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && e.CompanyId == cycle.CompanyId, ct).ConfigureAwait(false);
            }
            else
            {
                var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && e.CompanyId == cycle.CompanyId && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
                employment = own.Count == 1 ? own[0] : null;
                if (employment is null)
                {
                    return (null, PeopleResult.Fields(Single("ownerEmploymentId", PerformanceRules.Required)));
                }
            }

            if (employment is null || !await scope.AllowsAsync(new Goal { CompanyId = employment.CompanyId, OwnerEmploymentId = employment.Id }, GoalAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
            {
                return (null, PeopleResult.NotFound);
            }

            if (!CurrentStatuses.Contains(employment.Status))
            {
                return (null, PeopleResult.Conflict(PerformanceRules.EmploymentClosed));
            }

            if (!await db.Set<ReviewParticipant>().AsNoTracking().AnyAsync(p => p.CycleId == cycle.Id && p.EmploymentId == employment.Id && p.Status != PerformanceStatus.Excluded, ct).ConfigureAwait(false))
            {
                return (null, PeopleResult.Fields(Single("ownerEmploymentId", PerformanceRules.OwnerInvalid)));
            }

            template = new Goal { CompanyId = employment.CompanyId, OwnerEmploymentId = employment.Id };
        }

        if (unitId is not null && !await scope.AllowsAsync(template, GoalAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return (template, null);
    }

    /// <summary>Checks the text, weight and target of a goal and returns the parsed target.</summary>
    private static (Dictionary<string, string[]> Errors, GoalTarget? Target) CheckGoal(string? title, string? description, string? perspective, decimal? weight, JsonElement? target, string? framework, bool frameworkNeeded)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (PerformanceRules.CheckGoalText(title, description, perspective) is { } t)
        {
            errors["title"] = [t];
        }

        if (PerformanceRules.CheckWeight(weight) is { } w)
        {
            errors["weight"] = [w];
        }

        if (frameworkNeeded && (framework is null || !PerformanceRules.Frameworks.Contains(framework)))
        {
            errors["framework"] = [PerformanceRules.FrameworkInvalid];
        }

        var (parsed, problem) = PerformanceRules.ParseTarget(target);
        if (problem is not null)
        {
            errors["target"] = [problem];
        }

        return (errors, parsed);
    }

    private static JsonDocument TargetDocument(JsonElement original) => JsonDocument.Parse(original.GetRawText());

    public async Task<PeopleResult> CreateGoalAsync(GoalInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (errors, _) = CheckGoal(input.Title, input.Description, input.Perspective, input.Weight, input.Target, input.Framework, true);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(input.CycleId, async () =>
        {
            var (cycle, failure) = await OpenCycleForAsync(input.CycleId, [.. OpenForNew], cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            var (place, refused) = await PlaceAsync(cycle!, input.OwnerEmploymentId, input.OrgUnitId, input.CompanyGoal == true, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            var now = clock.UtcNow;
            var goal = new Goal
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = cycle!.CompanyId,
                CycleId = cycle.Id,
                OwnerEmploymentId = place!.OwnerEmploymentId,
                OrgUnitId = place.OrgUnitId,
                Framework = input.Framework!,
                Title = input.Title!.Trim(),
                Description = Trimmed(input.Description),
                Weight = input.Weight,
                Target = TargetDocument(input.Target!.Value),
                DueDate = input.DueDate,
                Perspective = Trimmed(input.Perspective),
                VersionNo = 1,
                Status = PerformanceStatus.Draft,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(goal);
            var people = await PeopleAsync(goal.OwnerEmploymentId is { } o ? [o] : [], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: GoalView(goal, people));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The goal, when it exists and the caller may manage it (the data scope of the grant); the reason otherwise.</summary>
    private async Task<(Goal? Goal, PeopleResult? Failure)> ManagedAsync(Guid goalId, long? rowVersion, CancellationToken ct, bool tracked = true)
    {
        var goal = await (tracked ? db.Set<Goal>() : db.Set<Goal>().AsNoTracking()).FirstOrDefaultAsync(g => g.Id == goalId, ct).ConfigureAwait(false);
        if (goal is null || !await scope.AllowsAsync(goal, GoalAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (goal.SupersededAt is not null || goal.Status == PerformanceStatus.GoalCancelled)
        {
            return (null, PeopleResult.Conflict(PerformanceRules.GoalNotEditable));
        }

        if (rowVersion is { } v && v != goal.RowVersion)
        {
            return (null, PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency));
        }

        return (goal, null);
    }

    public async Task<PeopleResult> UpdateGoalAsync(Guid goalId, GoalInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (goal, failure) = await ManagedAsync(goalId, input.RowVersion, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (goal!.Status != PerformanceStatus.Draft || goal.PreviousGoalId is not null)
            {
                return PeopleResult.Conflict(PerformanceRules.GoalNotEditable);
            }

            if (Waiting(goal))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalWaiting);
            }

            var (_, closed) = await OpenCycleForAsync(goal.CycleId, [.. OpenForChange], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            var title = input.Title ?? goal.Title;
            var description = input.Description ?? goal.Description;
            var perspective = input.Perspective ?? goal.Perspective;
            var weight = input.Weight ?? goal.Weight;
            var target = input.Target ?? goal.Target.RootElement.Clone();
            var (errors, _) = CheckGoal(title, description, perspective, weight, target, goal.Framework, false);
            if (weight != goal.Weight && (goal.ParentGoalId is not null || await HasLiveChildrenAsync(goal.Id, cancellationToken).ConfigureAwait(false)))
            {
                errors["weight"] = [PerformanceRules.WeightLocked];
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            goal.Title = title.Trim();
            goal.Description = Trimmed(description);
            goal.Perspective = Trimmed(perspective);
            goal.Weight = weight;
            goal.Target = JsonDocument.Parse(target.GetRawText());
            goal.DueDate = input.DueDate ?? goal.DueDate;
            EmploymentApplier.Bump(goal, clock.UtcNow, actor.UserId);
            var people = await PeopleAsync(goal.OwnerEmploymentId is { } o ? [o] : [], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: GoalView(goal, people));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> HasLiveChildrenAsync(Guid goalId, CancellationToken ct) =>
        await db.Set<Goal>().AnyAsync(g => g.ParentGoalId == goalId && g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled && !(g.PreviousGoalId != null && g.Status == PerformanceStatus.Draft), ct).ConfigureAwait(false);

    public async Task<PeopleResult> CascadeAsync(Guid goalId, CascadeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        if (input.Children is not { Count: > 0 } children)
        {
            return PeopleResult.Fields(Single("children", PerformanceRules.ChildrenRequired));
        }

        if (children.Count > PerformanceRules.MaxChildren)
        {
            return PeopleResult.Fields(Single("children", PerformanceRules.TooMany));
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (parent, failure) = await ManagedAsync(goalId, null, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (parent!.Status is not (PerformanceStatus.GoalAgreed or PerformanceStatus.GoalInProgress) || Waiting(parent))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalNotApproved);
            }

            if (await db.Set<Goal>().AnyAsync(g => g.PreviousGoalId == parent.Id && g.Status == PerformanceStatus.Draft, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(PerformanceRules.VersionPending);
            }

            var (cycle, closed) = await OpenCycleForAsync(parent.CycleId, [.. OpenForNew], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            if (parent.Weight is not { } parentWeight || !PerformanceRules.WeightsAddUp(parentWeight, children.Select(c => c.Weight ?? 0m)))
            {
                return PeopleResult.Fields(Single("children", PerformanceRules.WeightsMismatch));
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var rows = new List<Goal>();
            var now = clock.UtcNow;
            for (var i = 0; i < children.Count; i++)
            {
                var c = children[i];
                var (e, _) = CheckGoal(c.Title, c.Description, null, c.Weight, c.Target, parent.Framework, false);
                foreach (var (key, value) in e)
                {
                    errors[$"children[{i}].{key}"] = value;
                }

                if (c.OwnerEmploymentId is null && c.OrgUnitId is null)
                {
                    errors[$"children[{i}].ownerEmploymentId"] = [PerformanceRules.Required];
                    continue;
                }

                var (place, refused) = await PlaceAsync(cycle!, c.OwnerEmploymentId, c.OrgUnitId, false, cancellationToken).ConfigureAwait(false);
                if (refused is not null)
                {
                    if (refused.Outcome == PeopleOutcome.NotFound)
                    {
                        return refused;
                    }

                    errors[$"children[{i}].ownerEmploymentId"] = [refused.FieldErrors?.Values.FirstOrDefault()?.FirstOrDefault() ?? refused.Error ?? PerformanceRules.OwnerInvalid];
                    continue;
                }

                if (e.Count > 0)
                {
                    continue;
                }

                rows.Add(new Goal
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = parent.CompanyId,
                    CycleId = parent.CycleId,
                    OwnerEmploymentId = place!.OwnerEmploymentId,
                    OrgUnitId = place.OrgUnitId,
                    ParentGoalId = parent.Id,
                    Framework = parent.Framework,
                    Title = c.Title!.Trim(),
                    Description = Trimmed(c.Description),
                    Weight = c.Weight,
                    Target = TargetDocument(c.Target!.Value),
                    DueDate = c.DueDate,
                    VersionNo = 1,
                    Status = PerformanceStatus.Draft,
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                });
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            // A cascade replaces the set: the live sub-goals of the parent (and what hangs below them) are cancelled, the new set is written, and the weights are checked at commit.
            await CancelBelowAsync(parent.Id, now, cancellationToken).ConfigureAwait(false);
            db.AddRange(rows);
            var people = await PeopleAsync(rows.Where(r => r.OwnerEmploymentId != null).Select(r => r.OwnerEmploymentId!.Value).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { parentGoalId = parent.Id, children = rows.Select(r => GoalView(r, people)).ToList() });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Cancels the live goals below a goal, level by level (the caller saves).</summary>
    private async Task CancelBelowAsync(Guid goalId, DateTimeOffset now, CancellationToken ct)
    {
        var level = new List<Guid> { goalId };
        while (level.Count > 0)
        {
            var below = await db.Set<Goal>().Where(g => g.ParentGoalId != null && level.Contains(g.ParentGoalId.Value) && g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled).ToListAsync(ct).ConfigureAwait(false);
            foreach (var g in below)
            {
                g.Status = PerformanceStatus.GoalCancelled;
                EmploymentApplier.Bump(g, now, actor.UserId);
            }

            level = [.. below.Select(g => g.Id)];
        }
    }

    public async Task<PeopleResult> SubmitGoalAsync(Guid goalId, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (goal, failure) = await ManagedAsync(goalId, rowVersion, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (goal!.Status != PerformanceStatus.Draft || goal.PreviousGoalId is not null)
            {
                return PeopleResult.Conflict(PerformanceRules.GoalNotEditable);
            }

            if (Waiting(goal))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalWaiting);
            }

            var (cycle, closed) = await OpenCycleForAsync(goal.CycleId, [.. OpenForChange], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            return await StartApprovalAsync(goal, cycle!, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the approval route of a goal: the line manager of the owner decides (HR when the goal has no person or no manager).</summary>
    private async Task<PeopleResult> StartApprovalAsync(Goal goal, ReviewCycle cycle, CancellationToken ct)
    {
        Employment? owner = goal.OwnerEmploymentId is { } o ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == o, ct).ConfigureAwait(false) : null;
        var now = clock.UtcNow;
        if (owner is not null)
        {
            var today = await applier.TodayAsync(goal.CompanyId, now, ct).ConfigureAwait(false);
            goal.LineManagerEmploymentId = (await AssignmentsAsync([owner.Id], today, ct).ConfigureAwait(false)).GetValueOrDefault(owner.Id).ManagerId;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(goal.CompanyId.ToString()),
            ["goal"] = JsonSerializer.SerializeToElement(goal.Title),
            ["cycle"] = JsonSerializer.SerializeToElement(cycle.Name),
            ["framework"] = JsonSerializer.SerializeToElement(goal.Framework),
            ["version"] = JsonSerializer.SerializeToElement((goal.VersionNo ?? 1).ToString(CultureInfo.InvariantCulture)),
            ["owner"] = JsonSerializer.SerializeToElement(owner?.EmployeeNo ?? (goal.OrgUnitId is not null ? "unit" : "company")),
        };
        if (owner is not null)
        {
            values["employment"] = JsonSerializer.SerializeToElement(owner.Id.ToString()); // the manager step follows the owner's employment (R-305)
            if (owner.UserRef is { } user)
            {
                values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
            }
        }

        var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        var started = await workflow.StartAsync(new WorkflowStartRequest(PerformanceEvents.GoalDocumentType, goal.Id, goal.CompanyId, owner is null ? [] : await OwnEmployment.UsersAsync(db, owner, ct).ConfigureAwait(false), values), transaction, ct).ConfigureAwait(false);
        goal.WorkflowInstanceId = started.InstanceId;
        EmploymentApplier.Bump(goal, now, actor.UserId);
        var people = await PeopleAsync(goal.OwnerEmploymentId is { } own ? [own] : [], ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { goal = GoalView(goal, people), instanceId = started.InstanceId });
    }

    public async Task<PeopleResult> NewVersionAsync(Guid goalId, GoalInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (goal, failure) = await ManagedAsync(goalId, input.RowVersion, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (goal!.Status is not (PerformanceStatus.GoalAgreed or PerformanceStatus.GoalInProgress))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalNotApproved);
            }

            if (await db.Set<Goal>().AnyAsync(g => g.PreviousGoalId == goal.Id && g.Status == PerformanceStatus.Draft, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(PerformanceRules.VersionPending);
            }

            var (cycle, closed) = await OpenCycleForAsync(goal.CycleId, [.. OpenForChange], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            var title = input.Title ?? goal.Title;
            var description = input.Description ?? goal.Description;
            var perspective = input.Perspective ?? goal.Perspective;
            var weight = input.Weight ?? goal.Weight;
            var target = input.Target ?? goal.Target.RootElement.Clone();
            var (errors, _) = CheckGoal(title, description, perspective, weight, target, goal.Framework, false);
            if (weight != goal.Weight && (goal.ParentGoalId is not null || await HasLiveChildrenAsync(goal.Id, cancellationToken).ConfigureAwait(false)))
            {
                errors["weight"] = [PerformanceRules.WeightLocked];
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            var now = clock.UtcNow;
            var next = new Goal
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = goal.CompanyId,
                CycleId = goal.CycleId,
                OwnerEmploymentId = goal.OwnerEmploymentId,
                OrgUnitId = goal.OrgUnitId,
                ParentGoalId = goal.ParentGoalId,
                Framework = goal.Framework,
                Title = title.Trim(),
                Description = Trimmed(description),
                Weight = weight,
                Target = JsonDocument.Parse(target.GetRawText()),
                DueDate = input.DueDate ?? goal.DueDate,
                Perspective = Trimmed(perspective),
                VersionNo = (goal.VersionNo ?? 1) + 1,
                PreviousGoalId = goal.Id,
                Status = PerformanceStatus.Draft,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            await db.KeepUnseenAsync("hrm.goals", goal, next, cancellationToken).ConfigureAwait(false); // R-3198
            db.Add(next);
            return await StartApprovalAsync(next, cycle!, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelGoalAsync(Guid goalId, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (goal, failure) = await ManagedAsync(goalId, rowVersion, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (Waiting(goal!))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalWaiting);
            }

            if (await db.Set<Goal>().AnyAsync(g => g.PreviousGoalId == goal!.Id && g.Status == PerformanceStatus.Draft, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(PerformanceRules.VersionPending);
            }

            var (_, closed) = await OpenCycleForAsync(goal!.CycleId, [.. OpenForChange], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            var now = clock.UtcNow;
            goal.Status = PerformanceStatus.GoalCancelled;
            EmploymentApplier.Bump(goal, now, actor.UserId);
            await CancelBelowAsync(goal.Id, now, cancellationToken).ConfigureAwait(false);
            var people = await PeopleAsync(goal.OwnerEmploymentId is { } o ? [o] : [], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: GoalView(goal, people));
        }, cancellationToken).ConfigureAwait(false);
    }

    // ---- reads -----------------------------------------------------------------------------------------------------------------------------------------------

    public async Task<PeopleResult> GoalsAsync(Guid? cycleId, Guid? employmentId, Guid? orgUnitId, string? view, int? limit, int? offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyAsync(db.Set<Goal>().AsNoTracking().Where(g => g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled && !(g.PreviousGoalId != null && g.Status == PerformanceStatus.Draft)), GoalAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (cycleId is { } c)
        {
            query = query.Where(g => g.CycleId == c);
        }

        if (employmentId is { } e)
        {
            query = query.Where(g => g.OwnerEmploymentId == e);
        }

        if (orgUnitId is { } u)
        {
            query = query.Where(g => g.OrgUnitId == u);
        }

        var mine = await db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == actor.UserId).Select(x => x.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        query = Trimmed(view) switch
        {
            "mine" => query.Where(g => g.OwnerEmploymentId != null && mine.Contains(g.OwnerEmploymentId.Value)),
            "team" => query.Where(g => g.OwnerEmploymentId != null && !mine.Contains(g.OwnerEmploymentId.Value)),
            "shared" => query.Where(g => g.OwnerEmploymentId == null),
            _ => query,
        };
        var rows = await query.OrderBy(g => g.CreatedAt).ThenBy(g => g.Id).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 1000, 1, 5000)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await ViewsAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    private async Task<List<object>> ViewsAsync(IReadOnlyList<Goal> rows, CancellationToken ct)
    {
        var ids = rows.Select(g => g.Id).ToList();
        var people = await PeopleAsync(rows.Where(g => g.OwnerEmploymentId != null).Select(g => g.OwnerEmploymentId!.Value).Distinct().ToList(), ct).ConfigureAwait(false);
        var pending = await db.Set<Goal>().AsNoTracking().Where(g => g.PreviousGoalId != null && ids.Contains(g.PreviousGoalId.Value) && g.Status == PerformanceStatus.Draft)
            .Select(g => new { Key = g.PreviousGoalId!.Value, g.Id }).ToDictionaryAsync(x => x.Key, x => x.Id, ct).ConfigureAwait(false);
        var kids = await db.Set<Goal>().AsNoTracking().Where(g => g.ParentGoalId != null && ids.Contains(g.ParentGoalId.Value) && g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled && !(g.PreviousGoalId != null && g.Status == PerformanceStatus.Draft))
            .GroupBy(g => g.ParentGoalId!.Value).Select(x => new { x.Key, N = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct).ConfigureAwait(false);
        var unitIds = rows.Where(g => g.OrgUnitId != null).Select(g => g.OrgUnitId!.Value).Distinct().ToList();
        var units = unitIds.Count == 0 ? null : (await org.FindAsync(OrgRecordKind.OrgUnit, unitIds, ct).ConfigureAwait(false)).ToDictionary(u => u.Id);
        return [.. rows.Select(g => GoalView(g, people, pending, kids.GetValueOrDefault(g.Id), units))];
    }

    public async Task<PeopleResult> GoalAsync(Guid goalId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var goal = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (goal is null || !await scope.AllowsAsync(goal, GoalAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var chain = new List<Goal> { goal };
        while (chain[^1].PreviousGoalId is { } previous)
        {
            var back = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == previous, cancellationToken).ConfigureAwait(false);
            if (back is null)
            {
                break;
            }

            chain.Add(back);
        }

        var views = await ViewsAsync([goal], cancellationToken).ConfigureAwait(false);
        var parent = goal.ParentGoalId is { } p ? await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == p, cancellationToken).ConfigureAwait(false) : null;
        var canManage = await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(goal, GoalAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            goal = views[0],
            parent = parent is null ? null : new { id = parent.Id, title = parent.Title, weight = parent.Weight },
            versions = chain.Select(g => new { id = g.Id, versionNo = g.VersionNo ?? 1, status = g.Status, approvedAt = g.ApprovedAt, supersededAt = g.SupersededAt }).ToList(),
            canManage,
        });
    }

    public async Task<PeopleResult> TreeAsync(Guid cycleId, Guid? rootGoalId, CancellationToken cancellationToken)
    {
        if (!await db.Set<ReviewCycle>().AsNoTracking().AnyAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var all = await GoalsAsync(cycleId, null, null, null, 5000, null, cancellationToken).ConfigureAwait(false);
        if (all.Outcome != PeopleOutcome.Done || rootGoalId is null)
        {
            return all;
        }

        // The subtree below one goal: walk the parent links of what the caller may read.
        var rows = await scope.ApplyAsync(db.Set<Goal>().AsNoTracking().Where(g => g.CycleId == cycleId && g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled && !(g.PreviousGoalId != null && g.Status == PerformanceStatus.Draft)), GoalAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var list = await rows.ToListAsync(cancellationToken).ConfigureAwait(false);
        var keep = new HashSet<Guid> { rootGoalId.Value };
        bool grew;
        do
        {
            grew = false;
            foreach (var g in list.Where(g => g.ParentGoalId is { } p && keep.Contains(p) && !keep.Contains(g.Id)))
            {
                keep.Add(g.Id);
                grew = true;
            }
        }
        while (grew);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await ViewsAsync([.. list.Where(g => keep.Contains(g.Id))], cancellationToken).ConfigureAwait(false) });
    }

    /// <summary>For whom the caller may make goals beyond single persons (B159, R-3869): the company for who runs its rounds, a unit for who may manage the goals of units (asked for the own unit).</summary>
    private async Task<IReadOnlyList<string>> GoalLevelsAsync(Guid company, IReadOnlyCollection<Guid> own, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ManageGoals, ct).ConfigureAwait(false))
        {
            return [];
        }

        var levels = new List<string>();
        if (await MayManageCycleAsync(company, ct).ConfigureAwait(false))
        {
            levels.Add("company");
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var unit = own.Count == 0 ? null : await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => own.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).Select(a => (Guid?)a.OrgUnitId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (await scope.AllowsAsync(new Goal { CompanyId = company, OrgUnitId = unit }, GoalAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            levels.Add("unit");
        }

        return levels;
    }

    public async Task<PeopleResult> MyAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadGoals, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = mine.Select(e => e.Id).ToList();
        var participations = await (from p in db.Set<ReviewParticipant>().AsNoTracking()
                                    join c in db.Set<ReviewCycle>().AsNoTracking() on p.CycleId equals c.Id
                                    where ids.Contains(p.EmploymentId) && p.Status != PerformanceStatus.Excluded && c.Status != PerformanceStatus.Draft
                                    orderby c.PeriodStart descending
                                    select new { p, c }).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        // The rounds somebody answers for without taking part (B159): as a line manager of participants, or as HR. They follow the person's own ones.
        var taken = participations.Select(x => x.c.Id).ToList();
        var asManager = db.Set<ReviewCycle>().AsNoTracking().Where(c => db.Set<ReviewParticipant>().Any(p => p.CycleId == c.Id && p.ManagerEmploymentId != null && ids.Contains(p.ManagerEmploymentId.Value) && p.Status != PerformanceStatus.Excluded));
        var led = asManager;
        if (await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, cancellationToken).ConfigureAwait(false))
        {
            // Who runs the rounds, not who may read their names: that right is wider than what a person answers for.
            var run = await scope.ApplyAsync(db.Set<ReviewCycle>().AsNoTracking(), ReviewCycleAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false);
            var runIds = run.Select(c => c.Id);
            led = db.Set<ReviewCycle>().AsNoTracking().Where(c => runIds.Contains(c.Id) || asManager.Any(l => l.Id == c.Id));
        }

        var others = await led.Where(c => c.Status != PerformanceStatus.Draft && !taken.Contains(c.Id)).OrderByDescending(c => c.PeriodStart).ThenBy(c => c.Name).ThenBy(c => c.Id).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        var cycleIds = taken.Concat(others.Select(c => c.Id)).ToList();
        var levels = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var company in participations.Select(x => x.c.CompanyId).Concat(others.Select(c => c.CompanyId)).Distinct().ToList())
        {
            levels[company] = await GoalLevelsAsync(company, [.. mine.Where(e => e.CompanyId == company).Select(e => e.Id)], cancellationToken).ConfigureAwait(false);
        }

        var counts = await db.Set<Goal>().AsNoTracking().Where(g => g.CycleId != null && cycleIds.Contains(g.CycleId.Value) && g.OwnerEmploymentId != null && ids.Contains(g.OwnerEmploymentId.Value)
                                                                    && g.SupersededAt == null && g.Status != PerformanceStatus.GoalCancelled && !(g.PreviousGoalId != null && g.Status == PerformanceStatus.Draft))
            .GroupBy(g => new { g.CycleId, g.Status }).Select(x => new { x.Key.CycleId, x.Key.Status, N = x.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var team = await db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.ManagerEmploymentId != null && ids.Contains(p.ManagerEmploymentId.Value) && cycleIds.Contains(p.CycleId) && p.Status != PerformanceStatus.Excluded)
            .GroupBy(p => p.CycleId).Select(x => new { x.Key, N = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employments = mine.Select(e => new { id = e.Id, employeeNo = e.EmployeeNo }).ToList(),
            cycles = participations.Select(x => (x.c, Participant: (ReviewParticipant?)x.p)).Concat(others.Select(c => (c, Participant: (ReviewParticipant?)null))).Select(x => new
            {
                cycleId = x.c.Id,
                companyId = x.c.CompanyId,
                name = x.c.Name,
                cycleType = x.c.CycleType,
                periodStart = x.c.PeriodStart,
                periodEnd = x.c.PeriodEnd,
                status = x.c.Status,
                phases = x.c.Phases.RootElement,
                participantId = x.Participant?.Id,
                employmentId = x.Participant?.EmploymentId,
                participantStatus = x.Participant?.Status,
                goalsByStatus = counts.Where(n => n.CycleId == x.c.Id).ToDictionary(n => n.Status, n => n.N),
                teamSize = team.GetValueOrDefault(x.c.Id),
                goalLevels = levels[x.c.CompanyId],
            }).ToList(),
        });
    }
}
