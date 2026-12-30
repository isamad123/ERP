using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Internal postings for employees (slice S1.66 Build item 22; FR-HRM-REC-15, FR-HRM-MOB-110, -111): postings marked <c>internal_only</c> of the company of the signed-in user's own
/// employment are listed, read and applied to here; there is no separate store. The application is the recruitment module's own: the employee's name and e-mail address come from their
/// person record, a candidate row (source <c>internal</c>) is made or found by that address and linked to the employment for reporting, the consent to the processing is given under the privacy
/// notice version in force, and the application then follows the same pipeline as any other. The line manager is told only while the setting <c>hrm.rec.internal_notify_manager</c> is on
/// (off by default, R-1326). The user is always the token's: nothing takes an employee, company or user id from input, and another person's application is "not found".
/// </summary>
internal sealed class InternalJobService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ISettings settings,
    IOrgStructure org,
    CareersKeys keys,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : IInternalJobService
{
    public const string NoEmployment = "errors.hrm.internal.no_employment";
    public const string NoticeNotSet = "errors.hrm.internal.notice_not_set";
    public const string NoticeVersion = "errors.hrm.internal.notice_version";
    public const string ConsentRequired = "errors.hrm.internal.consent_required";
    public const string AlreadyApplied = "errors.hrm.internal.already_applied";
    public const string NotOpen = "errors.hrm.internal.not_open";
    public const string NoEmail = "errors.hrm.internal.no_email";
    public const string FileQuestion = "errors.hrm.internal.file_question";
    public const string NotActive = "errors.hrm.application.not_active";

    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    public async Task<PeopleResult> ListAsync(int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InternalJobsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var companies = own.Select(e => e.CompanyId).Distinct().ToList();
        var open = Open(companies, now);
        var (pageNo, size) = RecruitmentSupport.Paging(page, pageSize);
        var total = await open.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await open.OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id).Skip((pageNo - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var applied = await AppliedAsync(rows.Select(r => r.Id).ToList(), cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(rows.Select(r => r.LocationId), rows.Select(r => (Guid?)r.OrgUnitId), cancellationToken).ConfigureAwait(false);
        var zones = await RecruitmentSupport.ZonesAsync(applier, rows.Select(r => r.CompanyId), cancellationToken).ConfigureAwait(false);
        var types = await EmploymentKinds.TypesAsync(optionLists, true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total, page = pageNo, pageSize = size,
            items = rows.Select(p => new
            {
                id = p.Id, title = p.Title, companyId = p.CompanyId, location = Name(names, p.LocationId), department = Name(names, p.OrgUnitId), employmentType = p.EmploymentType, employmentTypeName = TypeName(types, p.EmploymentType),
                language = p.Language, publishedAt = p.PublishedAt, closesAt = p.ClosesAt, closesOn = RecruitmentDays.Of(p.ClosesAt, zones[p.CompanyId]), applicationId = applied.TryGetValue(p.Id, out var mine) ? mine : (Guid?)null, applied = applied.ContainsKey(p.Id),
            }),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid postingId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InternalJobsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var companies = (await OwnAsync(cancellationToken).ConfigureAwait(false)).Select(e => e.CompanyId).Distinct().ToList();
        var posting = await Open(companies, now).FirstOrDefaultAsync(p => p.Id == postingId, cancellationToken).ConfigureAwait(false);
        if (posting is null)
        {
            return PeopleResult.NotFound; // a posting of another company, a public one, a closed one and an unknown one are the same
        }

        var questions = await db.Set<PostingQuestion>().AsNoTracking().Where(q => q.PostingId == posting.Id).OrderBy(q => q.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        var applied = await AppliedAsync([posting.Id], cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync([posting.LocationId], [posting.OrgUnitId], cancellationToken).ConfigureAwait(false);
        var notice = await NoticeAsync(cancellationToken).ConfigureAwait(false);
        var types = await EmploymentKinds.TypesAsync(optionLists, true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            id = posting.Id, title = posting.Title, description = RichText.Sanitize(posting.Description), companyId = posting.CompanyId, location = Name(names, posting.LocationId),
            department = Name(names, posting.OrgUnitId), employmentType = posting.EmploymentType, employmentTypeName = TypeName(types, posting.EmploymentType), language = posting.Language, publishedAt = posting.PublishedAt, closesAt = posting.ClosesAt,
            closesOn = RecruitmentDays.Of(posting.ClosesAt, await applier.ZoneAsync(posting.CompanyId, cancellationToken).ConfigureAwait(false)),
            applicationId = applied.TryGetValue(posting.Id, out var mine) ? mine : (Guid?)null, applied = applied.ContainsKey(posting.Id),
            noticeVersion = notice?.Version, notice = notice?.Texts,
            questions = questions.Where(q => q.Kind != "file").Select(q => new { id = q.Id, kind = q.Kind, required = q.Required, text = q.TextI18n.RootElement, options = q.Options?.RootElement }),
        });
    }

    public async Task<PeopleResult> ApplyAsync(Guid postingId, InternalApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InternalJobsApply, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var posting = await Open(own.Select(e => e.CompanyId).Distinct().ToList(), now).FirstOrDefaultAsync(p => p.Id == postingId, cancellationToken).ConfigureAwait(false);
        if (posting is null)
        {
            return PeopleResult.NotFound;
        }

        var employment = own.Where(e => e.CompanyId == posting.CompanyId).OrderBy(e => e.EmployeeNo, StringComparer.Ordinal).First();
        if (await NoticeAsync(cancellationToken).ConfigureAwait(false) is not { } notice)
        {
            return PeopleResult.Conflict(NoticeNotSet);
        }

        var version = notice.Version;

        if (request.Consent is not true)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["consent"] = [ConsentRequired] });
        }

        if (!string.Equals(request.NoticeVersion, version, StringComparison.Ordinal))
        {
            return PeopleResult.Conflict(NoticeVersion); // the person agreed to another text than the one in force (S1.95, R-3002)
        }

        var questions = await db.Set<PostingQuestion>().AsNoTracking().Where(q => q.PostingId == posting.Id).OrderBy(q => q.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var given = request.Answers ?? [];
        if (given.Count > questions.Count || given.Any(a => a.QuestionId is null || questions.All(q => q.Id != a.QuestionId)) || given.GroupBy(a => a.QuestionId).Any(g => g.Count() > 1))
        {
            errors["answers"] = [RecruitmentErrors.Invalid];
        }

        var answers = new List<(Guid QuestionId, JsonElement Value)>();
        foreach (var q in questions)
        {
            if (q.Kind == "file")
            {
                if (q.Required)
                {
                    errors["answers." + q.Id] = [FileQuestion]; // a file cannot be sent from here: such a posting is applied to on the careers page's own form
                }

                continue;
            }

            var raw = given.FirstOrDefault(a => a.QuestionId == q.Id);
            var (value, error) = RecruitmentRules.Answer(
                new QuestionRule(q.Id, q.Kind, q.Required, q.Options is null ? [] : [.. q.Options.RootElement.EnumerateArray().Select(o => o.GetProperty("code").GetString() ?? string.Empty)], q.Knockout?.RootElement),
                raw is null ? null : raw.Value);
            if (error is not null)
            {
                errors["answers." + q.Id] = [error == "required" ? RecruitmentErrors.Required : error == "too_long" ? RecruitmentErrors.TooLong : RecruitmentErrors.Invalid];
            }
            else if (value is { } v)
            {
                answers.Add((q.Id, v));
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var person = await db.Set<Person>().AsNoTracking().FirstAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);
        var contacts = await db.Set<PersonContact>().AsNoTracking().Where(c => c.PersonId == person.Id && (c.Kind == "email_work" || c.Kind == "email_personal" || c.Kind == "mobile" || c.Kind == "phone"))
            .OrderByDescending(c => c.IsPrimary).ThenBy(c => c.Kind).ToListAsync(cancellationToken).ConfigureAwait(false);
        var email = contacts.Where(c => c.Kind is "email_work" or "email_personal").Select(c => RecruitmentRules.NormalizeEmail(c.Value)).FirstOrDefault(e => e is not null);
        if (email is null)
        {
            return PeopleResult.Conflict(NoEmail);
        }

        var phone = contacts.Where(c => c.Kind is "mobile" or "phone").Select(c => c.Value).FirstOrDefault(v => RecruitmentRules.PhoneDigits(v) is not null);
        var emailHash = await keys.HashAsync(email, CareersKeys.EmailPurpose, cancellationToken).ConfigureAwait(false);
        var phoneHash = phone is null ? null : await keys.HashAsync(RecruitmentRules.PhoneDigits(phone)!, CareersKeys.PhonePurpose, cancellationToken).ConfigureAwait(false);
        var requisition = await db.Set<Requisition>().AsNoTracking().FirstAsync(r => r.Id == posting.RequisitionId, cancellationToken).ConfigureAwait(false);
        var rules = questions.Where(q => q.Kind != "file").Select(q => new QuestionRule(q.Id, q.Kind, q.Required, q.Options is null ? [] : [.. q.Options.RootElement.EnumerateArray().Select(o => o.GetProperty("code").GetString() ?? string.Empty)], q.Knockout?.RootElement)).ToList();
        var knockouts = RecruitmentRules.Knockouts(rules, answers.ToDictionary(a => a.QuestionId, a => a.Value));
        var applicationId = Guid.CreateVersion7(now);
        var by = actor.UserId;

        try
        {
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"candidate:" + Convert.ToHexString(emailHash)}, 0))", cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.job_postings where id = {posting.Id} for share", cancellationToken).ConfigureAwait(false);
            var current = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == posting.Id, cancellationToken).ConfigureAwait(false);
            if (!RecruitmentRules.AcceptingInternal(current.Status, current.InternalOnly, current.OpensAt, current.ClosesAt, now))
            {
                return PeopleResult.NotFound;
            }

            // S1.66d review H1: an internal candidate is keyed by the employment, never by the address. A row that holds the address
            // but belongs to nobody or to another employment (another employee's, an outside candidate's) is never adopted or changed.
            var candidate = await db.Set<Candidate>().FirstOrDefaultAsync(c => c.EmploymentId == employment.Id && c.MergedIntoId == null, cancellationToken).ConfigureAwait(false);
            if (candidate is null)
            {
                var holder = await db.Set<Candidate>().AsNoTracking().AnyAsync(c => c.EmailHash == emailHash, cancellationToken).ConfigureAwait(false);
                if (holder)
                {
                    return PeopleResult.Conflict(NoEmail); // the address already belongs to another candidate row: HR sorts that out, the employee is not shown whose
                }
            }

            if (candidate is null)
            {
                candidate = new Candidate { Id = Guid.CreateVersion7(now), EmailHash = emailHash, Source = RecruitmentCodes.SourceInternal, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1 };
                db.Add(candidate);
            }
            else
            {
                if (candidate.AnonymisedAt is not null || candidate.MergedIntoId is not null)
                {
                    return PeopleResult.Conflict(NoEmail); // the address belongs to an erased or merged candidate row: HR sorts that out, the employee is not shown why
                }

                if (await db.Set<JobApplication>().AnyAsync(a => a.CandidateId == candidate.Id && a.PostingId == posting.Id, cancellationToken).ConfigureAwait(false))
                {
                    return PeopleResult.Conflict(AlreadyApplied);
                }

                EmploymentApplier.Bump(candidate, now, by);
                candidate.EmailHash = emailHash;
            }

            candidate.FirstName = person.FirstName;
            candidate.LastName = person.LastName ?? person.FirstName;
            candidate.Email = email;
            candidate.Phone = phone;
            candidate.PhoneHash = phoneHash;
            candidate.EmploymentId = employment.Id;
            candidate.LastAppliedAt = now;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.Add(new JobApplication
            {
                Id = applicationId,
                CompanyId = posting.CompanyId,
                CandidateId = candidate.Id,
                PostingId = posting.Id,
                RequisitionId = posting.RequisitionId,
                OrgUnitId = posting.OrgUnitId,
                Source = RecruitmentCodes.SourceInternal,
                SubmittedAt = now,
                ReviewNeeded = knockouts.Count > 0,
                Knockout = knockouts.Count > 0 ? RecruitmentSupport.Doc(knockouts.Select(k => new { questionId = k.QuestionId, reason = k.Reason })) : null,
                RecruiterUserId = requisition.RecruiterUserId,
                Status = RecruitmentCodes.Active,
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
                RowVersion = 1,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (questionId, value) in answers)
            {
                db.Add(new ApplicationAnswer
                {
                    Id = Guid.CreateVersion7(now), ApplicationId = applicationId, CandidateId = candidate.Id, QuestionId = questionId, Value = JsonDocument.Parse(value.GetRawText()),
                    CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1,
                });
            }

            db.Add(new CandidateConsent
            {
                Id = Guid.CreateVersion7(now), CandidateId = candidate.Id, Kind = RecruitmentCodes.ProcessConsent, Action = RecruitmentCodes.Given, NoticeVersion = version,
                ApplicationId = applicationId, GivenAt = now, Channel = RecruitmentCodes.SourceInternal, CreatedAt = now, CreatedBy = by,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (await NotifyManagerAsync(posting.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                var today = await applier.TodayAsync(posting.CompanyId, now, cancellationToken).ConfigureAwait(false);
                if (await LeaveWorkflowValues.LineManagerAsync(db, employment.Id, today, cancellationToken).ConfigureAwait(false) is { } manager)
                {
                    applier.RaiseFor(RecruitmentNames.InternalApplicationEvent, "hrm.application", applicationId, now, by, new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["application_id"] = applicationId,
                        ["company_id"] = posting.CompanyId,
                        ["employee_no"] = employment.EmployeeNo,
                        ["posting_title"] = posting.Title,
                        ["manager_user_id"] = manager,
                        ["link"] = "/recruitment?application=" + applicationId,
                    });
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName == "uq_applications_candidate_id_posting_id" ? AlreadyApplied : NoEmail);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "ck_applications_rules" })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.NotFound;
        }

        return new PeopleResult(PeopleOutcome.Created, Body: new { id = applicationId, postingId = posting.Id, status = RecruitmentCodes.Active, submittedAt = now });
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InternalJobsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employmentIds = (await OwnAsync(cancellationToken).ConfigureAwait(false)).Select(e => e.Id).ToList();
        var rows = await (from a in db.Set<JobApplication>().AsNoTracking()
                          join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                          join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                          where a.Source == RecruitmentCodes.SourceInternal && c.EmploymentId != null && employmentIds.Contains(c.EmploymentId.Value)
                          orderby a.SubmittedAt descending, a.Id
                          select new { a.Id, a.PostingId, p.Title, a.Status, a.SubmittedAt, a.WithdrawnAt }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r => new { id = r.Id, postingId = r.PostingId, postingTitle = r.Title, status = r.Status, submittedAt = r.SubmittedAt, withdrawnAt = r.WithdrawnAt }),
        });
    }

    public async Task<PeopleResult> WithdrawAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.InternalJobsApply, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employmentIds = (await OwnAsync(cancellationToken).ConfigureAwait(false)).Select(e => e.Id).ToList();
        await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
        var own = await (from a in db.Set<JobApplication>().AsNoTracking()
                         join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                         where a.Id == applicationId && a.Source == RecruitmentCodes.SourceInternal && c.EmploymentId != null && employmentIds.Contains(c.EmploymentId.Value)
                         select a.Id).AnyAsync(cancellationToken).ConfigureAwait(false);
        // The row to change is read in its own tracked query: a query that mixes a no-tracking source tracks nothing.
        var application = own ? await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false) : null;
        if (application is null)
        {
            return PeopleResult.NotFound; // another person's application is the same as none
        }

        if (application.Status != RecruitmentCodes.Active)
        {
            return PeopleResult.Conflict(NotActive);
        }

        var now = clock.UtcNow;
        application.Status = RecruitmentCodes.Withdrawn;
        application.WithdrawnAt = now;
        application.DispositionReason = "withdrawn_by_candidate";
        EmploymentApplier.Bump(application, now, actor.UserId);
        db.Add(new ApplicationStageHistory
        {
            Id = Guid.CreateVersion7(now), ApplicationId = application.Id, FromStageId = application.StageId, Kind = PipelineCodes.Withdraw, At = now, CreatedAt = now, CreatedBy = actor.UserId,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = application.Id, status = application.Status });
    }

    private async Task<List<Employment>> OwnAsync(CancellationToken ct)
    {
        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).ToListAsync(ct).ConfigureAwait(false);
        return own;
    }

    private static IReadOnlyDictionary<string, string>? TypeName(IReadOnlyList<Erp.Hrm.Application.People.CatalogueCode> types, string? code) => types.FirstOrDefault(t => t.Code == code)?.Name;

    private IQueryable<JobPosting> Open(List<Guid> companies, DateTimeOffset now) =>
        db.Set<JobPosting>().AsNoTracking().Where(p => companies.Contains(p.CompanyId) && p.Status == RecruitmentCodes.Published && p.InternalOnly
            && (p.OpensAt == null || p.OpensAt <= now) && (p.ClosesAt == null || p.ClosesAt > now));

    private async Task<Dictionary<Guid, Guid>> AppliedAsync(List<Guid> postingIds, CancellationToken ct)
    {
        var employmentIds = (await OwnAsync(ct).ConfigureAwait(false)).Select(e => e.Id).ToList();
        var rows = await (from a in db.Set<JobApplication>().AsNoTracking()
                          join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                          where postingIds.Contains(a.PostingId) && c.EmploymentId != null && employmentIds.Contains(c.EmploymentId.Value)
                          select new { a.PostingId, a.Id }).ToListAsync(ct).ConfigureAwait(false);
        return rows.GroupBy(r => r.PostingId).ToDictionary(g => g.Key, g => g.First().Id);
    }

    private async Task<bool> NotifyManagerAsync(Guid companyId, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmRecInternalNotifyManager, companyId, ct).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True;

    private async Task<Dictionary<Guid, IReadOnlyDictionary<string, string>>> NamesAsync(IEnumerable<Guid?> locations, IEnumerable<Guid?> units, CancellationToken ct)
    {
        var names = new Dictionary<Guid, IReadOnlyDictionary<string, string>>();
        foreach (var (kind, ids) in new[] { (OrgRecordKind.Location, locations), (OrgRecordKind.OrgUnit, units) })
        {
            var list = ids.Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
            if (list.Count == 0)
            {
                continue;
            }

            foreach (var record in await org.FindAsync(kind, list, ct).ConfigureAwait(false))
            {
                names[record.Id] = record.Name;
            }
        }

        return names;
    }

    private static IReadOnlyDictionary<string, string>? Name(Dictionary<Guid, IReadOnlyDictionary<string, string>> names, Guid? id) => id is { } k && names.TryGetValue(k, out var n) ? n : null;

    /// <summary>
    /// The privacy notice in force with its text, so that the person can read what they agree to (S1.95, R-3002). Published means a version and an English text,
    /// as on the public careers page (R-694); a missing Urdu text is left out.
    /// </summary>
    private async Task<Notice?> NoticeAsync(CancellationToken ct)
    {
        async Task<string> ReadAsync(string key) => Text(await settings.GetAsync(key, SettingContext.Customer, ct).ConfigureAwait(false));
        var version = await ReadAsync(HrmSettingKeys.HrmRecPrivacyNoticeVersion).ConfigureAwait(false);
        var english = await ReadAsync(HrmSettingKeys.HrmRecPrivacyNoticeEn).ConfigureAwait(false);
        var urdu = await ReadAsync(HrmSettingKeys.HrmRecPrivacyNoticeUr).ConfigureAwait(false);
        if (version.Length == 0 || english.Length == 0)
        {
            return null;
        }

        var texts = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = english };
        if (urdu.Length > 0)
        {
            texts["ur"] = urdu;
        }

        return new Notice(version, texts);
    }

    private sealed record Notice(string Version, IReadOnlyDictionary<string, string> Texts);

    private static string Text(EffectiveSetting setting) => setting.Value.ValueKind == JsonValueKind.String ? setting.Value.GetString() ?? string.Empty : string.Empty;
}
