using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Erp.Hrm.Infrastructure.Learning.Training;

internal sealed partial class TrainingService
{
    public async Task<PeopleResult> RulesAsync(Guid? courseId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRules, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyAsync(db.Set<MandatoryTrainingRule>().AsNoTracking(), MandatoryTrainingRuleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (courseId is { } c)
        {
            query = query.Where(r => r.CourseId == c);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(r => r.Status == status);
        }

        var rules = await query.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(MostRows).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rules.Select(r => r.Id).ToList();
        var counts = await db.Set<TrainingRequirement>().AsNoTracking().Where(r => ids.Contains(r.RuleId)).GroupBy(r => new { r.RuleId, r.Status }).Select(g => new { g.Key.RuleId, g.Key.Status, N = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var courseIds = rules.Select(r => r.CourseId).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(x => courseIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            rules = rules.Select(r => new
            {
                id = r.Id,
                companyId = r.CompanyId,
                courseId = r.CourseId,
                courseCode = courses.GetValueOrDefault(r.CourseId)?.Code,
                courseName = courses.TryGetValue(r.CourseId, out var course) ? Names(course.NameI18n) : null,
                appliesRule = r.AppliesRule.RootElement.Clone(),
                dueWithinDays = r.DueWithinDays,
                recurrenceMonths = r.RecurrenceMonths,
                startsOn = r.StartsOn,
                status = r.Status,
                rowVersion = r.RowVersion,
                counts = new
                {
                    due = counts.Where(x => x.RuleId == r.Id && x.Status == TrainingStatus.Due).Sum(x => x.N),
                    overdue = counts.Where(x => x.RuleId == r.Id && x.Status == TrainingStatus.Overdue).Sum(x => x.N),
                    completed = counts.Where(x => x.RuleId == r.Id && x.Status == TrainingStatus.Completed).Sum(x => x.N),
                    waived = counts.Where(x => x.RuleId == r.Id && x.Status == TrainingStatus.Waived).Sum(x => x.N),
                },
            }).ToList(),
        });
    }

    /// <summary>The field errors of a rule and the parsed rule; a location, branch, grade or unit the rule names must exist in the company.</summary>
    private async Task<(Dictionary<string, string[]> Errors, PolicyRule? Rule)> CheckRuleAsync(TrainingRuleInput input, Guid companyId, CancellationToken ct)
    {
        PolicyRule? rule = null;
        string? problem = null;
        if (input.AppliesRule is { } json)
        {
            (rule, problem) = PolicyRules.Parse(json, PolicyRules.Attributes);
            if (rule is not null && await UnknownRuleIdsAsync(companyId, rule, ct).ConfigureAwait(false))
            {
                problem = TrainingRules.RuleInvalid;
            }
        }

        return (TrainingRules.CheckRule(input.AppliesRule, problem, input.DueWithinDays, input.RecurrenceMonths, input.StartsOn), rule);
    }

    private async Task<bool> UnknownRuleIdsAsync(Guid companyId, PolicyRule rule, CancellationToken ct)
    {
        var grades = PolicyRules.Ids(rule, PolicyRules.Grade).Distinct().ToList();
        if (grades.Count > 0 && await db.Set<Grade>().AsNoTracking().CountAsync(g => grades.Contains(g.Id) && g.CompanyId == companyId, ct).ConfigureAwait(false) != grades.Count)
        {
            return true;
        }

        foreach (var (attribute, kind) in new[] { (PolicyRules.Unit, OrgRecordKind.OrgUnit), (PolicyRules.Branch, OrgRecordKind.Branch), (PolicyRules.Location, OrgRecordKind.Location) })
        {
            var ids = PolicyRules.Ids(rule, attribute).Distinct().ToList();
            if (ids.Count > 0 && (await org.FindAsync(kind, ids, ct).ConfigureAwait(false)).Count != ids.Count)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<PeopleResult> CreateRuleAsync(TrainingRuleInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.ManageRules, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.CompanyId is not { } companyId || !await MayManageRulesAsync(companyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (errors, rule) = await CheckRuleAsync(input, companyId, cancellationToken).ConfigureAwait(false);
        if (input.CourseId is not { } courseId)
        {
            errors["courseId"] = [TrainingRules.Required];
        }
        else if (!await db.Set<Course>().AsNoTracking().AnyAsync(c => c.Id == courseId && c.CompanyId == companyId && !c.IsDeleted && c.IsActive, cancellationToken).ConfigureAwait(false))
        {
            errors["courseId"] = [TrainingRules.CourseUnknown];
        }

        if (errors.Count > 0 || rule is null)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        return await InTransactionAsync(async () =>
        {
            var today = await applier.TodayAsync(companyId, now, cancellationToken).ConfigureAwait(false);
            var row = new MandatoryTrainingRule
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = companyId,
                CourseId = input.CourseId!.Value,
                AppliesRule = JsonDocument.Parse(input.AppliesRule!.Value.GetRawText()),
                DueWithinDays = input.DueWithinDays!.Value,
                RecurrenceMonths = input.RecurrenceMonths,
                StartsOn = input.StartsOn ?? today,
                Status = TrainingStatus.RuleActive,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var refresh = await new TrainingEngine(db, org).RefreshAsync(companyId, today, now, actor.UserId, row.Id, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, rowVersion = row.RowVersion, created = refresh.Created, completed = refresh.Completed });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateRuleAsync(Guid ruleId, TrainingRuleInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.ManageRules, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<MandatoryTrainingRule>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageRulesAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (errors, rule) = await CheckRuleAsync(input, peek.CompanyId, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0 || rule is null)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<MandatoryTrainingRule>().FirstAsync(r => r.Id == ruleId, cancellationToken).ConfigureAwait(false);
            if (row.Status != TrainingStatus.RuleActive)
            {
                return PeopleResult.Conflict(TrainingRules.RuleNotActive);
            }

            if (input.RowVersion is { } v && v != row.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            row.AppliesRule = JsonDocument.Parse(input.AppliesRule!.Value.GetRawText());
            row.DueWithinDays = input.DueWithinDays!.Value;
            row.RecurrenceMonths = input.RecurrenceMonths;
            row.StartsOn = input.StartsOn ?? row.StartsOn;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var refresh = await new TrainingEngine(db, org).RefreshAsync(row.CompanyId, today, now, actor.UserId, row.Id, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, rowVersion = row.RowVersion, created = refresh.Created, completed = refresh.Completed });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DeactivateRuleAsync(Guid ruleId, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ManageRules, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<MandatoryTrainingRule>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageRulesAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<MandatoryTrainingRule>().FirstAsync(r => r.Id == ruleId, cancellationToken).ConfigureAwait(false);
            if (rowVersion is { } v && v != row.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            if (row.Status == TrainingStatus.RuleInactive)
            {
                return PeopleResult.Conflict(TrainingRules.RuleNotActive);
            }

            row.Status = TrainingStatus.RuleInactive;
            EmploymentApplier.Bump(row, now, actor.UserId);
            var open = await db.Set<TrainingRequirement>().Where(r => r.RuleId == ruleId && (r.Status == TrainingStatus.Due || r.Status == TrainingStatus.Overdue)).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var r in open)
            {
                r.Status = TrainingStatus.Waived;
                r.WaivedReason = TrainingStatus.RuleDeactivated;
                EmploymentApplier.Bump(r, now, actor.UserId);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, rowVersion = row.RowVersion, waived = open.Count });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ApplyRuleAsync(Guid ruleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ManageRules, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<MandatoryTrainingRule>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ruleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageRulesAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (peek.Status != TrainingStatus.RuleActive)
        {
            return PeopleResult.Conflict(TrainingRules.RuleNotActive);
        }

        var now = clock.UtcNow;
        return await InTransactionAsync(async () =>
        {
            var today = await applier.TodayAsync(peek.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var refresh = await new TrainingEngine(db, org).RefreshAsync(peek.CompanyId, today, now, actor.UserId, ruleId, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = ruleId, created = refresh.Created, completed = refresh.Completed, nextRounds = refresh.NextRounds });
        }, cancellationToken).ConfigureAwait(false);
    }
}
