using System.Text.Json;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Microsoft.EntityFrameworkCore.Storage;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning;

internal sealed partial class LearningService
{
    private const int MostResults = 500;
    public const string ParticipantsMissing = "errors.hrm.learning.participants_missing";

    public async Task<PeopleResult> RecordResultsAsync(Guid sessionId, SessionResultsInput input, CancellationToken cancellationToken)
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

        var results = input.Results ?? [];
        if (results.Count == 0)
        {
            return PeopleResult.Conflict(LearningRules.NoParticipants);
        }

        if (results.Count > MostResults)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["results"] = [LearningRules.TooMany] });
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        for (var i = 0; i < results.Count; i++)
        {
            foreach (var (key, value) in LearningRules.CheckResult(results[i].Outcome, results[i].AttendancePct, results[i].Score))
            {
                errors[$"results[{i}].{key}"] = value;
            }

            if (results[i].EnrolmentId is null)
            {
                errors[$"results[{i}].enrolmentId"] = [LearningRules.Required];
            }

            if ((results[i].Result?.Length ?? 0) > 500)
            {
                errors[$"results[{i}].result"] = [LearningRules.TextTooLong];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(sessionId, async () =>
        {
            var session = await db.Set<CourseSession>().FirstAsync(s => s.Id == sessionId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            if (session.Status is not ("open" or "in_progress"))
            {
                return PeopleResult.Conflict(LearningRules.SessionNotHeld);
            }

            if (input.RowVersion is { } v && v != session.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            if (session.StartAt > now)
            {
                return PeopleResult.Conflict(LearningRules.SessionNotHeld); // results are recorded once the session has begun
            }

            var course = await db.Set<Course>().AsNoTracking().FirstAsync(c => c.Id == session.CourseId, cancellationToken).ConfigureAwait(false);
            var seated = await db.Set<SessionEnrollment>().Where(e => e.SessionId == sessionId && e.Status == "enrolled").ToListAsync(cancellationToken).ConfigureAwait(false);
            var named = results.Select(r => r.EnrolmentId!.Value).ToList();
            if (named.Distinct().Count() != named.Count || named.Any(id => seated.All(e => e.Id != id)))
            {
                return PeopleResult.Conflict(LearningRules.ParticipantUnknown);
            }

            var missing = seated.Where(e => !named.Contains(e.Id)).Select(e => e.Id).ToList();
            if (missing.Count > 0)
            {
                return PeopleResult.Conflict(ParticipantsMissing, new Dictionary<string, object?> { ["missing"] = missing });
            }

            var today = await applier.TodayAsync(session.CompanyId, now, cancellationToken).ConfigureAwait(false);
            var zone = await applier.ZoneAsync(session.CompanyId, cancellationToken).ConfigureAwait(false);
            var held = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.EndAt < now ? session.EndAt : now, zone).DateTime);
            foreach (var r in results.OrderBy(r => r.EnrolmentId))
            {
                var enrolment = seated.First(e => e.Id == r.EnrolmentId);
                if (r.CertificateFileId is { } file && !(await files.CurrentAsync(LearningEvents.OwnerType, enrolment.EmploymentId, db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false)).Contains(file))
                {
                    return PeopleResult.Conflict(LearningRules.FileUnknown);
                }

                if (r.ExpiresOn is { } expires && expires < held)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["expiresOn"] = [LearningRules.ExpiryInvalid] });
                }

                enrolment.Status = LearningRules.StatusOf(r.Outcome!);
                enrolment.AttendancePct = r.AttendancePct;
                enrolment.AssessmentScore = r.Score;
                enrolment.Feedback ??= r.Feedback is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } f ? JsonDocument.Parse(f.GetRawText()) : null; // what the participant said themselves is theirs (G34, R-3884)
                enrolment.DecidedAt = now;
                EmploymentApplier.Bump(enrolment, now, actor.UserId);
                if (LearningRules.EarnsRecord(r.Outcome!))
                {
                    db.Add(NewRecord(session.CompanyId, enrolment.EmploymentId, course.Id, enrolment.Id, EnglishName(course.NameI18n) ?? course.Code, held, course.DurationHours, r.Outcome!, r.Score, r.AttendancePct, Trimmed(r.Result), r.CertificateFileId, r.ExpiresOn ?? LearningRules.DefaultExpiry(held, course.AwardsCertification, course.CertificationValidMonths, r.Outcome!), enrolment.Feedback, "session", null, now));
                }
            }

            // Anyone still waiting is released: the session has taken place.
            foreach (var w in await db.Set<SessionEnrollment>().Where(e => e.SessionId == sessionId && (e.Status == "waitlisted" || e.Status == "nominated")).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                w.Status = "withdrawn";
                w.EndReason = "session_ended";
                w.DecidedAt = now;
                EmploymentApplier.Bump(w, now, actor.UserId);
            }

            session.Status = "completed";
            session.CompletedAt = now;
            EmploymentApplier.Bump(session, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = session.Id, status = session.Status, recorded = results.Count(r => LearningRules.EarnsRecord(r.Outcome!)), today });
        }, cancellationToken).ConfigureAwait(false);
    }

    private LearningRecord NewRecord(Guid companyId, Guid employmentId, Guid? courseId, Guid? enrolmentId, string title, DateOnly completedOn, decimal? hours, string outcome, decimal? score, decimal? attendance, string? result, Guid? certificate, DateOnly? expires, JsonDocument? feedback, string source, Guid? corrects, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = companyId,
        EmploymentId = employmentId,
        CourseId = courseId,
        EnrollmentId = enrolmentId,
        Title = title,
        CompletedOn = completedOn,
        Hours = hours,
        Result = result,
        CertificateFileId = certificate,
        ExpiresOn = expires,
        Source = source,
        Outcome = outcome,
        Score = score,
        AttendancePct = attendance,
        Feedback = feedback,
        CorrectsRecordId = corrects,
        CreatedAt = now,
        CreatedBy = actor.UserId,
        UpdatedAt = now,
        UpdatedBy = actor.UserId,
        RowVersion = 1,
    };

    private async Task<PeopleResult?> CheckRecordAsync(string? title, DateOnly? completedOn, decimal? hours, string? outcome, decimal? score, decimal? attendance, DateOnly? expiresOn, Guid companyId, Guid employmentId, Guid? file, CancellationToken ct)
    {
        var errors = LearningRules.CheckResult(outcome ?? "completed", attendance, score, hours);
        if (Trimmed(title) is not { } t)
        {
            errors["title"] = [LearningRules.Required];
        }
        else if (t.Length > 300)
        {
            errors["title"] = [LearningRules.TextTooLong];
        }

        var today = await applier.TodayAsync(companyId, clock.UtcNow, ct).ConfigureAwait(false);
        if (completedOn is null)
        {
            errors["completedOn"] = [LearningRules.Required];
        }
        else if (completedOn > today)
        {
            errors["completedOn"] = [LearningRules.PeriodInvalid];
        }

        if (expiresOn is { } e && completedOn is { } c && e < c)
        {
            errors["expiresOn"] = [LearningRules.ExpiryInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (file is { } f && !(await files.CurrentAsync(LearningEvents.OwnerType, employmentId, null, ct).ConfigureAwait(false)).Contains(f))
        {
            return PeopleResult.Conflict(LearningRules.FileUnknown);
        }

        return null;
    }

    public async Task<PeopleResult> AddExternalRecordAsync(ExternalRecordInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Record, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.EmploymentId is not { } employmentId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [LearningRules.Required] });
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsAsync(new LearningRecord { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, LearningRecordAccess.Scope, "record", Source, cancellationToken).ConfigureAwait(false))
        {
            // A manager's picker also finds the manager: said in words, for their own employment only (R-3873).
            return employment?.UserRef == actor.UserId && employment.UserRef is not null ? PeopleResult.Forbidden(LearningRules.OwnRecord) : PeopleResult.NotFound;
        }

        if (input.CourseId is { } cid && !await db.Set<Course>().AnyAsync(c => c.Id == cid && c.CompanyId == employment.CompanyId && !c.IsDeleted, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(LearningRules.CourseUnknown);
        }

        var refused = await CheckRecordAsync(input.Title, input.CompletedOn, input.Hours, input.Outcome, input.Score, null, input.ExpiresOn, employment.CompanyId, employment.Id, input.CertificateFileId, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            return refused;
        }

        var now = clock.UtcNow;
        var row = NewRecord(employment.CompanyId, employment.Id, input.CourseId, null, Trimmed(input.Title)!, input.CompletedOn!.Value, input.Hours, input.Outcome ?? "completed", input.Score, null, Trimmed(input.Result), input.CertificateFileId, input.ExpiresOn, null, "external", null, now);
        db.Add(row);
        return await SaveRecordAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CorrectRecordAsync(Guid recordId, RecordCorrectionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.Record, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var old = await db.Set<LearningRecord>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == recordId, cancellationToken).ConfigureAwait(false);
        if (old is null || !await scope.AllowsAsync(old, LearningRecordAccess.Scope, "record", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await db.Set<LearningRecord>().AnyAsync(r => r.CorrectsRecordId == recordId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(LearningRules.AlreadyCorrected);
        }

        // What the person was not shown comes from the record they correct (R-3198); a value they send for it is refused below.
        var unseen = await db.UnseenAsync("hrm.learning_records", cancellationToken).ConfigureAwait(false);
        input = input with
        {
            Title = string.IsNullOrWhiteSpace(input.Title) && unseen.Contains("title") ? old.Title : input.Title,
            CompletedOn = input.CompletedOn ?? (unseen.Contains("completed_on") ? old.CompletedOn : null),
            Hours = input.Hours ?? (unseen.Contains("hours") ? old.Hours : null),
            Outcome = input.Outcome ?? (unseen.Contains("outcome") ? old.Outcome : null),
            Score = input.Score ?? (unseen.Contains("score") ? old.Score : null),
            AttendancePct = input.AttendancePct ?? (unseen.Contains("attendance_pct") ? old.AttendancePct : null),
            Result = input.Result ?? (unseen.Contains("result") ? old.Result : null),
            CertificateFileId = input.CertificateFileId ?? (unseen.Contains("certificate_file_id") ? old.CertificateFileId : null),
            ExpiresOn = input.ExpiresOn ?? (unseen.Contains("expires_on") ? old.ExpiresOn : null),
        };

        var refused = await CheckRecordAsync(input.Title, input.CompletedOn, input.Hours, input.Outcome, input.Score, input.AttendancePct, input.ExpiresOn, old.CompanyId, old.EmploymentId, input.CertificateFileId, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            return refused;
        }

        var now = clock.UtcNow;
        var row = NewRecord(old.CompanyId, old.EmploymentId, old.CourseId, old.EnrollmentId, Trimmed(input.Title)!, input.CompletedOn!.Value, input.Hours, input.Outcome ?? "completed", input.Score, input.AttendancePct, Trimmed(input.Result), input.CertificateFileId, input.ExpiresOn, old.Feedback, "correction", old.Id, now);
        await db.KeepUnseenAsync("hrm.learning_records", old, row, cancellationToken).ConfigureAwait(false);
        db.Add(row);
        return await SaveRecordAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> SaveRecordAsync(LearningRecord row, PeopleOutcome outcome, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Erp.Hrm.Infrastructure.People.PersonService.Refusal(pg);
        }

        return new PeopleResult(outcome, Body: new { id = row.Id, correctsRecordId = row.CorrectsRecordId, employmentId = row.EmploymentId });
    }

    /// <summary>
    /// The participant's own word on a session (G34, B164, R-3874; FR-HRM-LND-03). It is kept with the seat, because a learning record is never changed; the record shows it through its seat. Who runs the courses of
    /// the company reads it on the roster, nobody else.
    /// </summary>
    public async Task<PeopleResult> GiveFeedbackAsync(Guid enrolmentId, SessionFeedbackInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<SessionEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == enrolmentId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, SessionEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            || !await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == peek.EmploymentId && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var errors = LearningRules.CheckFeedback(input.Rating, input.Comment);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(peek.SessionId, async () =>
        {
            var row = await db.Set<SessionEnrollment>().FirstAsync(e => e.Id == enrolmentId, cancellationToken).ConfigureAwait(false);
            var session = await db.Set<CourseSession>().AsNoTracking().FirstAsync(s => s.Id == row.SessionId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            if (!LearningRules.FeedbackOpen(row.Status, session.Status, session.EndAt, now))
            {
                return PeopleResult.Conflict(LearningRules.FeedbackNotOpen);
            }

            row.Feedback = JsonSerializer.SerializeToDocument(new { rating = input.Rating!.Value, comment = Trimmed(input.Comment) });
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, feedback = row.Feedback.RootElement });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------------------------------------ reads of a person's learning

    public async Task<PeopleResult> MyLearningAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        Employment? employment;
        if (employmentId is { } id && id != Guid.Empty)
        {
            employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
            employment = own.Count == 1 ? own[0] : null;
            if (employment is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [LearningRules.Required] });
            }
        }

        if (employment is null || !await scope.AllowsAsync(new LearningRecord { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, LearningRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var records = await db.Set<LearningRecord>().AsNoTracking().Where(r => r.EmploymentId == employment.Id).OrderByDescending(r => r.CompletedOn).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var replaced = records.Where(r => r.CorrectsRecordId is not null).Select(r => r.CorrectsRecordId!.Value).ToHashSet();
        var enrolments = new List<object>();
        if (await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            var covered = await scope.ApplyAsync(db.Set<SessionEnrollment>().AsNoTracking(), SessionEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false); // of this person (S1.84c, R-2600)
            var rows = await (from e in covered
                              join s in db.Set<CourseSession>().AsNoTracking() on e.SessionId equals s.Id
                              join c in db.Set<Course>().AsNoTracking() on s.CourseId equals c.Id
                              where e.EmploymentId == employment.Id
                              orderby s.StartAt descending
                              select new { e, s, c }).Take(300).ToListAsync(cancellationToken).ConfigureAwait(false);
            enrolments.AddRange(rows.Select(x => (object)new
            {
                id = x.e.Id,
                sessionId = x.s.Id,
                courseId = x.c.Id,
                courseCode = x.c.Code,
                courseName = Names(x.c.NameI18n),
                status = x.e.Status,
                startAt = x.s.StartAt,
                endAt = x.s.EndAt,
                venue = x.s.Venue,
                url = x.c.Url,
                sessionStatus = x.s.Status,
                overBudget = x.e.OverBudget,
                endReason = x.e.EndReason,
                instanceId = x.e.WorkflowInstanceId,
                feedback = employment.UserRef == actor.UserId ? x.e.Feedback?.RootElement : null,
                canGiveFeedback = employment.UserRef == actor.UserId && LearningRules.FeedbackOpen(x.e.Status, x.s.Status, x.s.EndAt, clock.UtcNow),
                canWithdraw = x.e.Status is "enrolled" or "waitlisted" && x.s.Status is "open" && x.s.StartAt > clock.UtcNow,
            }));
        }

        var courseIds = records.Where(r => r.CourseId is not null).Select(r => r.CourseId!.Value).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
        var canRecord = await permissions.HasPermissionAsync(LearningPermissions.Record, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(new LearningRecord { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, LearningRecordAccess.Scope, "record", Source, cancellationToken).ConfigureAwait(false);
        var person = (await PeopleAsync([employment.Id], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(employment.Id);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            name = person?.Name,
            canRecord,
            enrolments,
            records = records.Select(r => new
            {
                id = r.Id,
                courseId = r.CourseId,
                courseCode = r.CourseId is { } cid ? courses.GetValueOrDefault(cid)?.Code : null,
                title = r.Title,
                completedOn = r.CompletedOn,
                hours = r.Hours,
                outcome = r.Outcome,
                score = r.Score,
                attendancePct = r.AttendancePct,
                result = r.Result,
                certificateFileId = r.CertificateFileId,
                expiresOn = r.ExpiresOn,
                source = r.Source,
                correctsRecordId = r.CorrectsRecordId,
                replaced = replaced.Contains(r.Id),
                enrolmentId = r.EnrollmentId,
            }).ToList(),
        });
    }

    public async Task<PeopleResult> TeamAsync(int? limit, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var take = Math.Clamp(limit ?? 200, 1, 500);
        var now = clock.UtcNow;
        var rows = await scope.ApplyAsync(db.Set<SessionEnrollment>().AsNoTracking().Where(e => e.Status == "nominated" || e.Status == "enrolled" || e.Status == "waitlisted"), SessionEnrollmentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var list = await (from e in rows
                          join s in db.Set<CourseSession>().AsNoTracking() on e.SessionId equals s.Id
                          join c in db.Set<Course>().AsNoTracking() on s.CourseId equals c.Id
                          where s.EndAt > now && s.Status != "cancelled"
                          orderby s.StartAt, e.Id
                          select new { e, s, c }).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync(list.Select(x => x.e.EmploymentId).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        var recent = new List<object>();
        if (await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false))
        {
            var records = await scope.ApplyAsync(db.Set<LearningRecord>().AsNoTracking(), LearningRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            var latest = await records.Where(r => !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id)).OrderByDescending(r => r.CompletedOn).ThenBy(r => r.Id).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
            var names = await PeopleAsync(latest.Select(r => r.EmploymentId).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
            recent.AddRange(latest.Select(r => (object)new
            {
                id = r.Id,
                employmentId = r.EmploymentId,
                employeeNo = names.GetValueOrDefault(r.EmploymentId)?.No,
                name = names.GetValueOrDefault(r.EmploymentId)?.Name,
                title = r.Title,
                completedOn = r.CompletedOn,
                outcome = r.Outcome,
                expiresOn = r.ExpiresOn,
            }));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            enrolments = list.Select(x => new
            {
                id = x.e.Id,
                employmentId = x.e.EmploymentId,
                employeeNo = people.GetValueOrDefault(x.e.EmploymentId)?.No,
                name = people.GetValueOrDefault(x.e.EmploymentId)?.Name,
                status = x.e.Status,
                overBudget = x.e.OverBudget,
                sessionId = x.s.Id,
                courseCode = x.c.Code,
                courseName = Names(x.c.NameI18n),
                startAt = x.s.StartAt,
                instanceId = x.e.WorkflowInstanceId,
            }).ToList(),
            recentRecords = recent,
        });
    }
}
