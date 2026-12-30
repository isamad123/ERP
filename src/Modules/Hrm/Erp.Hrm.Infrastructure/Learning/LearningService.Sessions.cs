using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning;

internal sealed partial class LearningService
{
    public async Task<PeopleResult> CatalogueAsync(string? search, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadCourses, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var courses = await scope.ApplyAsync(db.Set<Course>().AsNoTracking().Where(c => !c.IsDeleted && c.IsActive), CourseAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var term = Trimmed(search)?.ToLowerInvariant();
        var list = await courses.OrderBy(c => c.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (term is not null)
        {
            list = [.. list.Where(c => c.Code.Contains(term, StringComparison.OrdinalIgnoreCase) || Names(c.NameI18n).Values.Any(n => n.Contains(term, StringComparison.OrdinalIgnoreCase)))];
        }

        var ids = list.Select(c => c.Id).ToList();
        var now = clock.UtcNow;
        var managed = await ManagedSessionsAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await scope.ApplyAsync(db.Set<CourseSession>().AsNoTracking().Where(s => ids.Contains(s.CourseId) && s.EndAt > now && (s.Status == "open" || (s.Status == "planned" && managed.Any(m => m.Id == s.Id)))), CourseSessionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var upcoming = await sessions.OrderBy(s => s.StartAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var counts = await CountsAsync(upcoming.Select(s => s.Id).ToList(), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = list.Select(c => new
            {
                id = c.Id,
                code = c.Code,
                name = Names(c.NameI18n),
                delivery = c.Delivery,
                provider = c.Provider,
                durationHours = c.DurationHours,
                description = c.DescriptionI18n is null ? null : Names(c.DescriptionI18n),
                costPerParticipant = c.CostPerParticipant,
                currencyCode = c.CurrencyCode,
                awardsCertification = c.AwardsCertification,
                certificationValidMonths = c.CertificationValidMonths,
                url = c.Url,
                prerequisites = c.PrerequisiteCodes ?? [],
                competencies = c.Competencies ?? [],
                sessions = upcoming.Where(s => s.CourseId == c.Id).Select(s => SessionView(s, counts)).ToList(),
            }).ToList(),
        });
    }

    /// <summary>The sessions the caller manages: the right counts for its own company (S1.84c, R-2600).</summary>
    private async Task<IQueryable<CourseSession>> ManagedSessionsAsync(CancellationToken ct) =>
        await permissions.HasPermissionAsync(LearningPermissions.Manage, ct).ConfigureAwait(false)
            ? await scope.ApplyActionAsync(db.Set<CourseSession>().AsNoTracking(), CourseSessionAccess.Scope, LearningPermissions.Manage, Source, ct).ConfigureAwait(false)
            : db.Set<CourseSession>().AsNoTracking().Where(s => false);

    private sealed record Counts(int Taken, int Waiting, int Pending);

    private async Task<Dictionary<Guid, Counts>> CountsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct)
    {
        var rows = await db.Set<SessionEnrollment>().AsNoTracking().Where(e => sessionIds.Contains(e.SessionId)).Select(e => new { e.SessionId, e.Status }).ToListAsync(ct).ConfigureAwait(false);
        return rows.GroupBy(r => r.SessionId).ToDictionary(g => g.Key, g => new Counts(g.Count(x => LearningRules.HoldsSeat(x.Status)), g.Count(x => x.Status == "waitlisted"), g.Count(x => x.Status == "nominated")));
    }

    private static object SessionView(CourseSession s, IReadOnlyDictionary<Guid, Counts> counts)
    {
        var c = counts.GetValueOrDefault(s.Id) ?? new Counts(0, 0, 0);
        return new
        {
            id = s.Id,
            courseId = s.CourseId,
            status = s.Status,
            startAt = s.StartAt,
            endAt = s.EndAt,
            venue = s.Venue,
            locationId = s.LocationId,
            trainer = s.Trainer,
            capacity = s.Capacity,
            seatsTaken = c.Taken,
            seatsLeft = LearningRules.SeatsLeft(s.Capacity, c.Taken),
            waitlisted = c.Waiting,
            pending = c.Pending,
            cancelReason = s.CancelReason,
            rowVersion = s.RowVersion,
        };
    }

    public async Task<PeopleResult> SessionsAsync(Guid? courseId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadSessions, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var manager = await permissions.HasPermissionAsync(LearningPermissions.Manage, cancellationToken).ConfigureAwait(false);
        var query = db.Set<CourseSession>().AsNoTracking().AsQueryable();
        var managed = await ManagedSessionsAsync(cancellationToken).ConfigureAwait(false);
        query = query.Where(s => s.Status == "open" || s.Status == "completed" || managed.Any(m => m.Id == s.Id));

        if (courseId is { } cid)
        {
            query = query.Where(s => s.CourseId == cid);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(s => s.Status == status);
        }

        query = await scope.ApplyAsync(query, CourseSessionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var sessions = await query.OrderByDescending(s => s.StartAt).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var counts = await CountsAsync(sessions.Select(s => s.Id).ToList(), cancellationToken).ConfigureAwait(false);
        var courseIds = sessions.Select(s => s.CourseId).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            canManage = manager,
            items = sessions.Select(s => new { session = SessionView(s, counts), courseCode = courses.GetValueOrDefault(s.CourseId)?.Code, courseName = courses.TryGetValue(s.CourseId, out var c) ? Names(c.NameI18n) : null }).ToList(),
        });
    }

    public async Task<PeopleResult> SessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadSessions, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var session = await db.Set<CourseSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || !await scope.AllowsAsync(session, CourseSessionAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var manager = await MayManageAsync(session.CompanyId, cancellationToken).ConfigureAwait(false);
        if (!manager && session.Status != "open" && session.Status != "completed")
        {
            return PeopleResult.NotFound;
        }

        var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, cancellationToken).ConfigureAwait(false);
        var counts = await CountsAsync([session.Id], cancellationToken).ConfigureAwait(false);
        var roster = new List<object>();
        if (await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            var rows = await scope.ApplyAsync(db.Set<SessionEnrollment>().AsNoTracking().Where(e => e.SessionId == sessionId), SessionEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            var list = await rows.OrderBy(e => e.Status == "waitlisted" ? 1 : 0).ThenBy(e => e.QueuedAt).ThenBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var people = await PeopleAsync(list.Select(e => e.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
            var position = 0;
            foreach (var e in list)
            {
                var waiting = e.Status == "waitlisted" ? ++position : (int?)null;
                var p = people.GetValueOrDefault(e.EmploymentId);
                roster.Add(new
                {
                    id = e.Id,
                    employmentId = e.EmploymentId,
                    employeeNo = p?.No,
                    name = p?.Name,
                    status = e.Status,
                    waitlistPosition = waiting,
                    nominated = e.NominatedBy is not null,
                    overBudget = e.OverBudget,
                    attendancePct = e.AttendancePct,
                    assessmentScore = e.AssessmentScore,
                    endReason = e.EndReason,
                    feedback = manager ? e.Feedback?.RootElement : null, // for who runs the courses, as the form tells the participant (G34, R-3874)
                    instanceId = e.WorkflowInstanceId,
                    rowVersion = e.RowVersion,
                });
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            session = SessionView(session, counts),
            course = new { id = course.Id, code = course.Code, name = Names(course.NameI18n), durationHours = course.DurationHours, delivery = course.Delivery, url = course.Url },
            canManage = manager,
            roster,
        });
    }

    private sealed record PersonLine(string No, string Name);

    private async Task<Dictionary<Guid, PersonLine>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          where employmentIds.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new PersonLine(r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))));
    }

    private static Dictionary<string, string[]> CheckSession(SessionInput input)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.StartAt is null)
        {
            errors["startAt"] = [LearningRules.Required];
        }

        if (input.EndAt is null)
        {
            errors["endAt"] = [LearningRules.Required];
        }

        if (input.StartAt is { } s && input.EndAt is { } e && e <= s)
        {
            errors["endAt"] = [LearningRules.PeriodInvalid];
        }

        if (input.Capacity is < 1)
        {
            errors["capacity"] = [LearningRules.CapacityInvalid];
        }

        if ((input.Venue?.Length ?? 0) > 300)
        {
            errors["venue"] = [LearningRules.TextTooLong];
        }

        if ((input.Trainer?.Length ?? 0) > 300)
        {
            errors["trainer"] = [LearningRules.TextTooLong];
        }

        return errors;
    }

    public async Task<PeopleResult> CreateSessionAsync(SessionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = CheckSession(input);
        if (input.CourseId is null)
        {
            errors["courseId"] = [LearningRules.Required];
        }

        var course = input.CourseId is { } id ? await db.Set<Course>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && !c.IsDeleted, cancellationToken).ConfigureAwait(false) : null;
        if (course is not null && !await MayManageAsync(course.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (input.CourseId is not null && course is null)
        {
            return PeopleResult.NotFound;
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var session = new CourseSession
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = course!.CompanyId,
            CourseId = course.Id,
            StartAt = input.StartAt!.Value.ToUniversalTime(),
            EndAt = input.EndAt!.Value.ToUniversalTime(),
            Venue = Trimmed(input.Venue),
            LocationId = input.LocationId,
            Trainer = Trimmed(input.Trainer),
            Capacity = input.Capacity,
            Status = "planned",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        db.Add(session);
        return await SaveAsync(session, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> SaveAsync(CourseSession session, PeopleOutcome outcome, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Erp.Hrm.Infrastructure.People.PersonService.Refusal(pg);
        }

        var counts = await CountsAsync([session.Id], ct).ConfigureAwait(false);
        return new PeopleResult(outcome, Body: SessionView(session, counts));
    }

    public async Task<PeopleResult> UpdateSessionAsync(Guid sessionId, SessionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<CourseSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var errors = CheckSession(input);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(sessionId, async () =>
        {
            var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
            if (session.Status is not ("planned" or "open"))
            {
                return PeopleResult.Conflict(LearningRules.NotPlanned);
            }

            if (input.RowVersion is { } v && v != session.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            var taken = await SeatsTakenAsync(session.Id, cancellationToken).ConfigureAwait(false);
            if (input.CourseId is { } course && course != session.CourseId)
            {
                if (await db.Set<SessionEnrollment>().AnyAsync(e => e.SessionId == session.Id && e.Status != "withdrawn", cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(LearningRules.SessionChangedAfterEnrolments);
                }

                if (!await db.Set<Course>().AnyAsync(c => c.Id == course && c.CompanyId == session.CompanyId && !c.IsDeleted, cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.NotFound;
                }

                session.CourseId = course;
            }

            if (input.Capacity is { } cap && cap < taken)
            {
                return PeopleResult.Conflict(LearningRules.CapacityBelowSeats);
            }

            session.StartAt = input.StartAt!.Value.ToUniversalTime();
            session.EndAt = input.EndAt!.Value.ToUniversalTime();
            session.Venue = Trimmed(input.Venue);
            session.LocationId = input.LocationId;
            session.Trainer = Trimmed(input.Trainer);
            session.Capacity = input.Capacity;
            EmploymentApplier.Bump(session, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PromoteAsync(session, clock.UtcNow, cancellationToken).ConfigureAwait(false); // a larger capacity frees seats for the waitlist
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var counts = await CountsAsync([session.Id], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: SessionView(session, counts));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OpenSessionAsync(Guid sessionId, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var session = await db.Set<CourseSession>().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || !await MayManageAsync(session.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (session.Status != "planned")
        {
            return PeopleResult.Conflict(LearningRules.NotPlanned);
        }

        if (rowVersion is { } v && v != session.RowVersion)
        {
            return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
        }

        if (session.StartAt <= clock.UtcNow)
        {
            return PeopleResult.Conflict(LearningRules.AlreadyStarted);
        }

        session.Status = "open";
        EmploymentApplier.Bump(session, clock.UtcNow, actor.UserId);
        return await SaveAsync(session, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelSessionAsync(Guid sessionId, SessionCancelInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<CourseSession>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await MayManageAsync(peek.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var reason = Trimmed(input.Reason);
        if (reason is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [LearningRules.Required] });
        }

        if (reason.Length > 500)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [LearningRules.TextTooLong] });
        }

        return await InTransactionAsync(sessionId, async () =>
        {
            var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
            if (session.Status is "completed" or "cancelled")
            {
                return PeopleResult.Conflict(LearningRules.NotPlanned);
            }

            if (input.RowVersion is { } v && v != session.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            var now = clock.UtcNow;
            var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, cancellationToken).ConfigureAwait(false);
            var affected = await db.Set<SessionEnrollment>().Where(e => e.SessionId == session.Id && (e.Status == "nominated" || e.Status == "enrolled" || e.Status == "waitlisted")).ToListAsync(cancellationToken).ConfigureAwait(false);
            var employments = await db.Set<Employment>().AsNoTracking().Where(e => affected.Select(a => a.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
            session.Status = "cancelled";
            session.CancelReason = reason;
            session.CancelledAt = now;
            EmploymentApplier.Bump(session, now, actor.UserId);
            foreach (var e in affected.OrderBy(a => a.Id))
            {
                e.Status = "withdrawn";
                e.EndReason = "session_cancelled";
                e.DecidedAt = now;
                EmploymentApplier.Bump(e, now, actor.UserId);
                Raise(LearningEvents.SessionCancelled, session, course, employments[e.EmploymentId], now, reason);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var counts = await CountsAsync([session.Id], cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { session = SessionView(session, counts), notified = affected.Count });
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Seats that came free go to the earliest on the waitlist (LND-02); the caller holds the session's lock and saves.</summary>
    internal Task PromoteAsync(CourseSession session, DateTimeOffset now, CancellationToken ct) => LearningSeats.PromoteAsync(db, applier, actor.UserId, session, now, ct);
}
