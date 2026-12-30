using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Training;

internal sealed partial class TrainingService
{
    /// <summary>The rows of required training the caller may read (their data scope), with the filters of the screen; the lists and the compliance report read through this one query.</summary>
    private async Task<IQueryable<TrainingRequirement>> ScopedRequirementsAsync(CancellationToken ct) =>
        await scope.ApplyAsync(db.Set<TrainingRequirement>().AsNoTracking(), TrainingRequirementAccess.Scope, "read", Source, ct).ConfigureAwait(false);

    private async Task<object> RequirementRowsAsync(List<TrainingRequirement> rows, int total, DateOnly? today, CancellationToken ct)
    {
        var people = await PeopleAsync(rows.Select(r => r.EmploymentId).Distinct().ToList(), ct).ConfigureAwait(false);
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => rows.Select(r => r.EmploymentId).Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
        var units = await UnitsAsync([.. employments.Select(e => (e.Id, e.CompanyId))], ct).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(units.Values, ct).ConfigureAwait(false);
        var ruleIds = rows.Select(r => r.RuleId).Distinct().ToList();
        var rules = await db.Set<MandatoryTrainingRule>().AsNoTracking().Where(r => ruleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        var courseIds = rules.Values.Select(r => r.CourseId).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var recordIds = rows.Where(r => r.LearningRecordId != null).Select(r => r.LearningRecordId!.Value).ToList();
        var expiries = await db.Set<LearningRecord>().AsNoTracking().Where(r => recordIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.ExpiresOn, ct).ConfigureAwait(false);
        // An open round that follows a completed one is a renewal: the list says so, as the report counts it (B165).
        var openOf = rows.Where(r => TrainingRules.IsOpen(r.Status)).Select(r => r.EmploymentId).Distinct().ToList();
        var renewed = (await db.Set<TrainingRequirement>().AsNoTracking().Where(r => openOf.Contains(r.EmploymentId) && ruleIds.Contains(r.RuleId) && r.Status == TrainingStatus.Completed).Select(r => new { r.RuleId, r.EmploymentId })
            .ToListAsync(ct).ConfigureAwait(false)).Select(r => (r.RuleId, r.EmploymentId)).ToHashSet();
        return new
        {
            total,
            requirements = rows.Select(r =>
            {
                var rule = rules.GetValueOrDefault(r.RuleId);
                var course = rule is null ? null : courses.GetValueOrDefault(rule.CourseId);
                var unit = units.GetValueOrDefault(r.EmploymentId);
                return new
                {
                    id = r.Id,
                    ruleId = r.RuleId,
                    employmentId = r.EmploymentId,
                    employeeNo = people.GetValueOrDefault(r.EmploymentId)?.No,
                    name = people.GetValueOrDefault(r.EmploymentId)?.Name,
                    unitId = unit,
                    unitName = unit is { } u ? unitNames.GetValueOrDefault(u) : null,
                    courseId = rule?.CourseId,
                    courseCode = course?.Code,
                    courseName = course is null ? null : Names(course.NameI18n),
                    dueDate = r.DueDate,
                    status = r.Status,
                    renewal = TrainingRules.IsOpen(r.Status) && renewed.Contains((r.RuleId, r.EmploymentId)),
                    daysOverdue = today is { } t && TrainingRules.IsOpen(r.Status) && r.DueDate < t ? t.DayNumber - r.DueDate.DayNumber : (int?)null,
                    completedOn = r.CompletedOn,
                    learningRecordId = r.LearningRecordId,
                    certificateExpiresOn = r.LearningRecordId is { } id ? expiries.GetValueOrDefault(id) : null,
                    waivedReason = r.WaivedReason,
                    rowVersion = r.RowVersion,
                };
            }).ToList(),
        };
    }

    public async Task<PeopleResult> RequirementsAsync(string? status, Guid? unitId, Guid? courseId, Guid? ruleId, Guid? employmentId, int? limit, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRequirements, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await ScopedRequirementsAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(r => r.Status == status);
        }

        if (ruleId is { } rid)
        {
            query = query.Where(r => r.RuleId == rid);
        }

        if (employmentId is { } eid)
        {
            query = query.Where(r => r.EmploymentId == eid);
        }

        if (courseId is { } cid)
        {
            query = query.Where(r => db.Set<MandatoryTrainingRule>().Any(x => x.Id == r.RuleId && x.CourseId == cid));
        }

        var all = await query.OrderBy(r => r.Status == TrainingStatus.Overdue ? 0 : r.Status == TrainingStatus.Due ? 1 : 2).ThenBy(r => r.DueDate).ThenBy(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (unitId is { } uid)
        {
            var employments = await db.Set<Employment>().AsNoTracking().Where(e => all.Select(r => r.EmploymentId).Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var units = await UnitsAsync([.. employments.Select(e => (e.Id, e.CompanyId))], cancellationToken).ConfigureAwait(false);
            all = [.. all.Where(r => units.GetValueOrDefault(r.EmploymentId) == uid)];
        }

        var take = Math.Clamp(limit ?? 200, 1, MostRows);
        var today = all.Count == 0 ? (DateOnly?)null : await applier.TodayAsync(all[0].CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await RequirementRowsAsync([.. all.Take(take)], all.Count, today, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> MyRequirementsAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRequirements, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var persons = await OwnAsync(employmentId, e => scope.AllowsAsync(new TrainingRequirement { CompanyId = e.CompanyId, EmploymentId = e.Id }, TrainingRequirementAccess.Scope, "read", Source, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (persons is null)
        {
            return PeopleResult.NotFound;
        }

        var own = persons.Select(e => e.Id).ToList();
        var query = (await ScopedRequirementsAsync(cancellationToken).ConfigureAwait(false)).Where(r => own.Contains(r.EmploymentId) && r.Status != TrainingStatus.Waived);
        var rows = await query.OrderBy(r => r.Status == TrainingStatus.Overdue ? 0 : r.Status == TrainingStatus.Due ? 1 : 2).ThenBy(r => r.DueDate).ThenBy(r => r.Id).Take(MostRows).ToListAsync(cancellationToken).ConfigureAwait(false);
        var today = rows.Count == 0 ? (DateOnly?)null : await applier.TodayAsync(rows[0].CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await RequirementRowsAsync(rows, rows.Count, today, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> WaiveAsync(Guid requirementId, TrainingWaiveInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Waive, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TrainingRequirement>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requirementId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TrainingRequirementAccess.Scope, "waive", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [TrainingRules.ReasonRequired] });
        }

        if (reason.Length > 500)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [LearningRules.TextTooLong] });
        }

        // FR-XM-32: nobody decides about themselves.
        var subjectUser = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == peek.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (subjectUser == actor.UserId)
        {
            return PeopleResult.Forbidden(TrainingRules.OwnRequirement);
        }

        var now = clock.UtcNow;
        return await InTransactionAsync(async () =>
        {
            var row = await db.Set<TrainingRequirement>().FirstAsync(r => r.Id == requirementId, cancellationToken).ConfigureAwait(false);
            if (!TrainingRules.IsOpen(row.Status))
            {
                return PeopleResult.Conflict(TrainingRules.AlreadyClosed);
            }

            row.Status = TrainingStatus.Waived;
            row.WaivedReason = reason;
            row.WaivedBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }
}
