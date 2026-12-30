using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Performance;

internal sealed partial class PerformanceService
{
    public async Task<PeopleResult> RecordProgressAsync(Guid goalId, ProgressInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(PerformancePermissions.RecordProgress, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == goalId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        if ((input.Comment?.Length ?? 0) > 2000)
        {
            return PeopleResult.Fields(Single("comment", PerformanceRules.TextTooLong));
        }

        if (input.FileIds is { Count: > PerformanceRules.MaxFiles })
        {
            return PeopleResult.Fields(Single("fileIds", PerformanceRules.TooMany));
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var (goal, failure) = await ManagedAsync(goalId, null, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                return failure;
            }

            if (goal!.Status is not (PerformanceStatus.GoalAgreed or PerformanceStatus.GoalInProgress))
            {
                return PeopleResult.Conflict(PerformanceRules.GoalNotApproved);
            }

            var (_, closed) = await OpenCycleForAsync(goal.CycleId, [.. OpenForChange], cancellationToken).ConfigureAwait(false);
            if (closed is not null)
            {
                return closed;
            }

            var (target, problem) = PerformanceRules.ParseTarget(goal.Target.RootElement);
            if (target is null)
            {
                return PeopleResult.Conflict(problem ?? PerformanceRules.TargetInvalid);
            }

            decimal? progress;
            JsonDocument? actual = null;
            if (input.Actual is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } a)
            {
                var number = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("value", out var inner) ? inner : a;
                if (!PerformanceRules.TryNumber(number, out var figure))
                {
                    return PeopleResult.Fields(Single("actual", PerformanceRules.ActualInvalid));
                }

                actual = JsonDocument.Parse("{\"value\":" + figure.ToString(CultureInfo.InvariantCulture) + "}");
                progress = PerformanceRules.Compute(target, figure);
                if (progress is null)
                {
                    // A goal without a number takes a percentage the person enters (the actual alone says nothing about progress).
                    if (PerformanceRules.CheckManualProgress(input.Progress) is { } bad)
                    {
                        return PeopleResult.Fields(Single("progress", input.Progress is null ? PerformanceRules.ProgressNeeded : bad));
                    }

                    progress = input.Progress;
                }
            }
            else
            {
                // Progress of a goal with a target figure is worked out from the figure. A percentage alone would leave the goal without the figure recorded before, or beside a figure that says
                // something else (B161, R-3870): nothing is changed and the person is asked for the figure.
                if (target.Direction != "none")
                {
                    return PeopleResult.Fields(Single("actual", PerformanceRules.FigureRequired));
                }

                if (PerformanceRules.CheckManualProgress(input.Progress) is { } bad)
                {
                    return PeopleResult.Fields(Single("progress", input.Progress is null ? PerformanceRules.ProgressNeeded : bad));
                }

                progress = input.Progress;
            }

            var fileIds = input.FileIds?.Distinct().ToArray();
            if (fileIds is { Length: > 0 })
            {
                var current = await files.CurrentAsync(PerformanceEvents.OwnerType, goal.Id, db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                if (fileIds.Any(f => !current.Contains(f)))
                {
                    return PeopleResult.Fields(Single("fileIds", PerformanceRules.FileUnknown));
                }
            }

            var now = clock.UtcNow;
            var update = new GoalUpdate
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = goal.CompanyId,
                GoalId = goal.Id,
                ProgressPct = progress,
                Actual = actual,
                Comment = Trimmed(input.Comment),
                FileIds = fileIds is { Length: > 0 } ? fileIds : null,
                CreatedAt = now,
                CreatedBy = actor.UserId,
            };
            db.Add(update);
            goal.ProgressPct = progress;
            goal.Actual = actual;
            goal.Status = PerformanceStatus.GoalInProgress;
            EmploymentApplier.Bump(goal, now, actor.UserId);
            var people = await PeopleAsync(goal.OwnerEmploymentId is { } o ? [o] : [], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { update = UpdateView(update), goal = GoalView(goal, people) });
        }, cancellationToken).ConfigureAwait(false);
    }

    private static object UpdateView(GoalUpdate u) => new
    {
        id = u.Id,
        goalId = u.GoalId,
        progress = u.ProgressPct,
        actual = u.Actual?.RootElement,
        comment = u.Comment,
        fileIds = u.FileIds ?? [],
        createdAt = u.CreatedAt,
        createdBy = u.CreatedBy,
    };

    public async Task<PeopleResult> ProgressHistoryAsync(Guid goalId, CancellationToken cancellationToken)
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

        // The history of a goal runs through its earlier versions (a new version carries the progress on).
        var ids = new List<Guid> { goal.Id };
        var step = goal;
        while (step.PreviousGoalId is { } previous)
        {
            var back = await db.Set<Goal>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == previous, cancellationToken).ConfigureAwait(false);
            if (back is null)
            {
                break;
            }

            ids.Add(back.Id);
            step = back;
        }

        var updates = await db.Set<GoalUpdate>().AsNoTracking().Where(u => ids.Contains(u.GoalId)).OrderByDescending(u => u.CreatedAt).ThenByDescending(u => u.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { goalId, items = updates.Select(UpdateView).ToList() });
    }
}
