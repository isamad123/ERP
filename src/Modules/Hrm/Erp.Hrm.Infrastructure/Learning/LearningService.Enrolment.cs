using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Learning;

internal sealed partial class LearningService
{
    /// <summary>What a request for a seat would meet: prerequisites, seats, cost and the unit's budget (read only; the request itself checks again under the lock).</summary>
    private sealed record Assessment(Course Course, CourseSession Session, IReadOnlyList<string> Missing, int Taken, decimal Cost, string? Currency, bool OverBudget, decimal Budget, decimal Committed, Guid? UnitId);

    private async Task<Assessment> AssessAsync(CourseSession session, Employment employment, DateOnly today, CancellationToken ct)
    {
        var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, ct).ConfigureAwait(false);
        var done = await DoneCourseCodesAsync(employment.Id, ct).ConfigureAwait(false);
        var missing = LearningRules.MissingPrerequisites(course.PrerequisiteCodes, done);
        var taken = await SeatsTakenAsync(session.Id, ct).ConfigureAwait(false);
        var cost = course.CostPerParticipant ?? 0m;
        var budget = await BudgetAsync(session.CompanyId, ct).ConfigureAwait(false);
        var (unit, _) = await AssignmentOfAsync(employment.Id, today, ct).ConfigureAwait(false);
        var committed = budget > 0m && unit is not null ? await CommittedAsync(session, unit.Value, course.CurrencyCode, today, ct).ConfigureAwait(false) : 0m;
        return new Assessment(course, session, missing, taken, cost, course.CurrencyCode, LearningRules.OverBudget(budget, committed, cost), budget, committed, unit);
    }

    /// <summary>Codes of the courses the person has passed or completed (the latest, uncorrected record of each).</summary>
    private async Task<List<string>> DoneCourseCodesAsync(Guid employmentId, CancellationToken ct)
    {
        var rows = await (from r in db.Set<LearningRecord>().AsNoTracking()
                          join c in db.Set<Course>().AsNoTracking() on r.CourseId equals c.Id
                          where r.EmploymentId == employmentId
                              && (r.Outcome == null || r.Outcome == "passed" || r.Outcome == "completed")
                              && !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id)
                          select c.Code).ToListAsync(ct).ConfigureAwait(false);
        return rows;
    }

    /// <summary>Cost already committed by the unit's people for sessions starting in the same calendar year (company time), in the same currency.</summary>
    private async Task<decimal> CommittedAsync(CourseSession session, Guid unitId, string? currency, DateOnly today, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(session.CompanyId, ct).ConfigureAwait(false);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.StartAt, zone).DateTime);
        var (from, to) = LearningRules.BudgetYear(day);
        var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(from.ToDateTime(TimeOnly.MinValue))).ToUniversalTime();
        var end = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue))).ToUniversalTime();
        var people = db.Set<EmploymentAssignment>().Where(a => a.OrgUnitId == unitId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).Select(a => a.EmploymentId);
        var costs = await (from e in db.Set<SessionEnrollment>().AsNoTracking()
                           join s in db.Set<CourseSession>().AsNoTracking() on e.SessionId equals s.Id
                           where people.Contains(e.EmploymentId) && s.StartAt >= start && s.StartAt < end && e.CostAmount != null && e.CurrencyCode == currency
                               && (e.Status == "nominated" || e.Status == "enrolled" || e.Status == "waitlisted" || e.Status == "attended" || e.Status == "completed" || e.Status == "failed" || e.Status == "no_show")
                           select e.CostAmount!.Value).ToListAsync(ct).ConfigureAwait(false);
        return costs.Sum();
    }

    public async Task<PeopleResult> CheckEnrolmentAsync(Guid sessionId, Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.Request, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var session = await db.Set<CourseSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || !await scope.AllowsActionAsync(session, CourseSessionAccess.Scope, LearningPermissions.Request, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (employment, failure) = await EmploymentAsync(employmentId, "request", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        if (employment.CompanyId != session.CompanyId)
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(session.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var a = await AssessAsync(session, employment, today, cancellationToken).ConfigureAwait(false);
        var existing = await db.Set<SessionEnrollment>().AsNoTracking().Where(e => e.SessionId == sessionId && e.EmploymentId == employment.Id).Select(e => e.Status).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var reasons = new List<string>();
        if (session.Status != "open")
        {
            reasons.Add(LearningRules.NotOpen);
        }

        if (session.StartAt <= clock.UtcNow)
        {
            reasons.Add(LearningRules.AlreadyStarted);
        }

        if (existing is not null && existing != "withdrawn")
        {
            reasons.Add(LearningRules.AlreadyEnrolled);
        }

        if (a.Missing.Count > 0)
        {
            reasons.Add(LearningRules.PrerequisitesMissing);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            sessionId,
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            allowed = reasons.Count == 0,
            reasons,
            missingPrerequisites = a.Missing,
            seatsLeft = LearningRules.SeatsLeft(session.Capacity, a.Taken),
            willWaitlist = !LearningRules.SeatFree(session.Capacity, a.Taken),
            cost = a.Cost,
            currencyCode = a.Currency,
            overBudget = a.OverBudget,
            budget = a.Budget,
            committed = a.Committed,
            existingStatus = existing,
        });
    }

    public async Task<PeopleResult> RequestEnrolmentAsync(EnrolmentRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Request, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.SessionId is not { } sessionId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["sessionId"] = [LearningRules.Required] });
        }

        var peek = await db.Set<CourseSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsActionAsync(peek, CourseSessionAccess.Scope, LearningPermissions.Request, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (employment, failure) = await EmploymentAsync(input.EmploymentId, "request", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        if (employment.CompanyId != peek.CompanyId)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(sessionId, async () =>
        {
            var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            if (session.Status != "open")
            {
                return PeopleResult.Conflict(LearningRules.NotOpen);
            }

            if (session.StartAt <= now)
            {
                return PeopleResult.Conflict(LearningRules.AlreadyStarted);
            }

            var today = await applier.TodayAsync(session.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var a = await AssessAsync(session, employment, today, cancellationToken).ConfigureAwait(false);
            if (a.Missing.Count > 0)
            {
                return PeopleResult.Conflict(LearningRules.PrerequisitesMissing, new Dictionary<string, object?> { ["missing"] = a.Missing });
            }

            var row = await db.Set<SessionEnrollment>().FirstOrDefaultAsync(e => e.SessionId == sessionId && e.EmploymentId == employment.Id, cancellationToken).ConfigureAwait(false);
            if (row is not null && row.Status != "withdrawn")
            {
                return PeopleResult.Conflict(LearningRules.AlreadyEnrolled);
            }

            var nominator = employment.UserRef == actor.UserId ? (Guid?)null : actor.UserId;
            if (row is null)
            {
                row = new SessionEnrollment
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = session.CompanyId,
                    SessionId = sessionId,
                    EmploymentId = employment.Id,
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                };
                db.Add(row);
            }
            else
            {
                EmploymentApplier.Bump(row, now, actor.UserId); // a withdrawn person asks again: the same row, one row per session and person
                row.QueuedAt = null;
                row.DecidedAt = null;
                row.EndReason = null;
            }

            row.Status = "nominated";
            row.NominatedBy = nominator;
            row.CostAmount = a.Course.CostPerParticipant;
            row.CurrencyCode = a.Course.CostPerParticipant is null ? null : a.Currency;
            row.OverBudget = a.OverBudget;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(session.CompanyId.ToString()),
                ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()), // the manager step follows the subject's employment (R-305)
                ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
                ["course"] = JsonSerializer.SerializeToElement(EnglishName(a.Course.NameI18n) ?? a.Course.Code),
                ["session_start"] = JsonSerializer.SerializeToElement(session.StartAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
                ["over_budget"] = JsonSerializer.SerializeToElement(row.OverBudget),
            };
            if (employment.UserRef is { } employee)
            {
                values["employee"] = JsonSerializer.SerializeToElement(employee.ToString());
            }

            var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            var started = await workflow.StartAsync(new WorkflowStartRequest(LearningEvents.DocumentType, row.Id, row.CompanyId, await OwnEmployment.UsersAsync(db, employment, cancellationToken).ConfigureAwait(false), values), transaction, cancellationToken).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            row.RowVersion++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new
            {
                id = row.Id,
                sessionId,
                employmentId = employment.Id,
                status = row.Status,
                instanceId = started.InstanceId,
                overBudget = row.OverBudget,
                onBehalf = nominator is not null,
                rowVersion = row.RowVersion,
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawEnrolmentAsync(Guid enrolmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.Request, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<SessionEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == enrolmentId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, SessionEnrollmentAccess.Scope, "request", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.SessionId, async () =>
        {
            var row = await db.Set<SessionEnrollment>().FirstAsync(e => e.Id == enrolmentId, cancellationToken).ConfigureAwait(false);
            if (row.Status == "nominated")
            {
                return PeopleResult.Conflict(LearningRules.UseWithdraw); // a request waiting for a decision is withdrawn through the approval (/api/wf)
            }

            if (row.Status is not ("enrolled" or "waitlisted"))
            {
                return PeopleResult.Conflict(LearningRules.NotWithdrawable);
            }

            var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == row.SessionId, cancellationToken).ConfigureAwait(false);
            if (session.Status is "completed" or "cancelled" || session.StartAt <= clock.UtcNow)
            {
                return PeopleResult.Conflict(LearningRules.NotWithdrawable);
            }

            var now = clock.UtcNow;
            row.Status = "withdrawn";
            row.EndReason = "withdrawn";
            row.DecidedAt = now;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PromoteAsync(session, now, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }
}
