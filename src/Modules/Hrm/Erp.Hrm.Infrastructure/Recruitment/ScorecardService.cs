using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Scorecard templates, an interviewer's own scorecards and the combined view (slice S1.66b Build item 12; FR-HRM-REC-07, BR-13). An interviewer fills and submits their
/// own card once; a submitted card never changes (database rule). With blind scoring on (the setting, or the pipeline's switch, fixed on the card when it was made) an
/// interviewer cannot read another's submitted card until their own cards of the application are submitted, and the server refuses the read: a screen that hides it is not
/// the control. Readers of all scores (HR, recruiters) see submitted cards only. A recommendation never moves an application: nothing here changes its stage, except that a
/// submitted card may make the stage's automatic rejection rule fire, where the pipeline switched that on.
/// </summary>
internal sealed class ScorecardService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    ApplicationFlow flow) : IScorecardService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private const int CommentLength = 2000;

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ templates

    public async Task<PeopleResult> TemplatesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("hrm.scorecard_templates.read", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = db.Set<ScorecardTemplate>().AsNoTracking().Where(t => !t.IsDeleted);
        if (companyId is { } company)
        {
            rows = rows.Where(t => t.CompanyId == company);
        }

        rows = await scope.ApplyAsync(rows, ScorecardTemplateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var list = await rows.OrderBy(t => t.CompanyId).ThenBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = list.Select(TemplateJson).ToList() });
    }

    public async Task<PeopleResult> CreateTemplateAsync(TemplateWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardTemplatesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var row = new ScorecardTemplate
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = write.CompanyId ?? Guid.Empty,
            Code = write.Code?.Trim() ?? string.Empty,
            IsActive = true,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (write.CompanyId is null)
        {
            errors["companyId"] = [RecruitmentErrors.Required];
        }

        if (!PipelineRules.ValidCode(row.Code))
        {
            errors["code"] = [string.IsNullOrEmpty(row.Code) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        Apply(row, write, errors, creating: true);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (!await scope.AllowsAsync(row, ScorecardTemplateAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            if (await db.Set<ScorecardTemplate>().AnyAsync(t => t.CompanyId == row.CompanyId && t.Code == row.Code && !t.IsDeleted, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [PipelineErrors.CodeTaken] });
            }

            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: TemplateJson(row));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateTemplateAsync(Guid id, TemplateWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardTemplatesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.RowVersion is null)
        {
            return PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.scorecard_templates where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var row = await db.Set<ScorecardTemplate>().FirstOrDefaultAsync(t => t.Id == id && !t.IsDeleted, cancellationToken).ConfigureAwait(false);
            if (row is null || !await scope.AllowsAsync(row, ScorecardTemplateAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (row.RowVersion != write.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var touchesCompetencies = write.Competencies is not null || write.ScaleMin is not null || write.ScaleMax is not null;
            if (touchesCompetencies && await db.Set<Scorecard>().AnyAsync(c => c.TemplateId == id, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(PipelineErrors.TemplateInUse); // a card that was made keeps the competencies it was made with: a change is a new template
            }

            Apply(row, write, errors, creating: false);
            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: TemplateJson(row));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the interviewer's own cards

    public async Task<PeopleResult> MineAsync(string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var rows = db.Set<Scorecard>().AsNoTracking().Where(c => own.Contains(c.InterviewerEmploymentId));
        if (!string.IsNullOrEmpty(status))
        {
            rows = rows.Where(c => c.Status == status);
        }

        var applied = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false); // R-3959
        var list = await (from c in rows
                          join i in db.Set<Interview>().AsNoTracking() on c.InterviewId equals i.Id
                          join a in db.Set<JobApplication>().AsNoTracking() on c.ApplicationId equals a.Id
                          join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                          where !applied.Contains(p.Id)
                          orderby i.StartsAt descending, c.Id
                          select new { c.Id, c.Status, c.SubmittedAt, c.Blind, i.Round, i.StartsAt, InterviewStatus = i.Status, PostingTitle = p.Title, InterviewId = i.Id }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = list.Select(x => new { id = x.Id, status = x.Status, submittedAt = x.SubmittedAt, blind = x.Blind, round = x.Round, startsAt = x.StartsAt, interviewStatus = x.InterviewStatus, postingTitle = x.PostingTitle, interviewId = x.InterviewId }).ToList(),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var card = await db.Set<Scorecard>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (card is null)
        {
            return PeopleResult.NotFound;
        }

        var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var applied = await OwnPostingAsync(card.ApplicationId, cancellationToken).ConfigureAwait(false);
        var mine = own.Contains(card.InterviewerEmploymentId) && await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false);
        if (!mine)
        {
            var refusal = await MayReadOthersAsync(card, own, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            if (card.Status != "submitted")
            {
                return PeopleResult.NotFound; // another person's draft is theirs alone
            }
        }

        return applied ?? new PeopleResult(PeopleOutcome.Done, Body: await CardJsonAsync(card, cancellationToken).ConfigureAwait(false));
    }

    public Task<PeopleResult> SaveAsync(Guid id, ScorecardWrite write, CancellationToken cancellationToken) => WriteAsync(id, write, submit: false, cancellationToken);

    public Task<PeopleResult> SubmitAsync(Guid id, ScorecardWrite write, CancellationToken cancellationToken) => WriteAsync(id, write, submit: true, cancellationToken);

    private async Task<PeopleResult> WriteAsync(Guid id, ScorecardWrite write, bool submit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.RowVersion is null)
        {
            return PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired);
        }

        var comment = write.Comment?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (comment is { Length: > CommentLength })
        {
            errors["comment"] = [RecruitmentErrors.TooLong];
        }

        if (write.Recommendation is not null && !ScorecardRules.Recommendations.Contains(write.Recommendation, StringComparer.Ordinal))
        {
            errors["recommendation"] = [RecruitmentErrors.Invalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.scorecards where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var card = await db.Set<Scorecard>().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
            var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
            if (card is null || !own.Contains(card.InterviewerEmploymentId))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnPostingAsync(card.ApplicationId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (card.RowVersion != write.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            if (card.Status == "submitted")
            {
                return PeopleResult.Conflict(PipelineErrors.CardSubmitted);
            }

            var interview = await db.Set<Interview>().AsNoTracking().FirstAsync(i => i.Id == card.InterviewId, cancellationToken).ConfigureAwait(false);
            if (interview.Status == "cancelled")
            {
                return PeopleResult.Conflict(PipelineErrors.NotScheduled);
            }

            var template = await db.Set<ScorecardTemplate>().AsNoTracking().FirstAsync(t => t.Id == card.TemplateId, cancellationToken).ConfigureAwait(false);
            var rule = TemplateRule(template);
            var now = clock.UtcNow;
            var ratings = await db.Set<ScorecardScore>().Where(s => s.ScorecardId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var r in write.Ratings ?? [])
            {
                if (r.Competency is null || rule.Competencies.All(c => c.Code != r.Competency) || r.Rating is not { } value || !ScorecardRules.OnScale(rule, value) || r.Comment is { Length: > CommentLength })
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["ratings"] = [RecruitmentErrors.Invalid] });
                }

                var existing = ratings.Find(s => s.CompetencyCode == r.Competency);
                if (existing is null)
                {
                    existing = new ScorecardScore { Id = Guid.CreateVersion7(now), ScorecardId = id, CompetencyCode = r.Competency, CreatedAt = now, CreatedBy = actor.UserId, RowVersion = 1 };
                    ratings.Add(existing);
                    db.Add(existing);
                }
                else
                {
                    existing.RowVersion++;
                }

                existing.Rating = value;
                existing.Comment = string.IsNullOrWhiteSpace(r.Comment) ? null : r.Comment.Trim();
                existing.UpdatedAt = now;
                existing.UpdatedBy = actor.UserId;
            }

            card.Comment = comment ?? card.Comment;
            card.Recommendation = write.Recommendation ?? card.Recommendation;
            var autoRejected = false;
            if (submit)
            {
                var byCode = ratings.ToDictionary(s => s.CompetencyCode, s => s.Rating, StringComparer.Ordinal);
                var overall = ScorecardRules.Overall(rule, byCode);
                if (overall is null || card.Recommendation is null)
                {
                    return PeopleResult.Conflict(PipelineErrors.CardIncomplete);
                }

                card.Overall = overall;
                card.Status = "submitted";
                card.SubmittedAt = now;
            }

            EmploymentApplier.Bump(card, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (submit)
            {
                autoRejected = await AfterSubmitAsync(card.ApplicationId, cancellationToken).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { id = card.Id, status = card.Status, overall = card.Overall, autoRejected, rowVersion = card.RowVersion });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the combined view

    public async Task<PeopleResult> SummaryAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
        if (application is null)
        {
            return PeopleResult.NotFound;
        }

        var own = await OwnEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var readsAll = await ReadsAllAsync(application, cancellationToken).ConfigureAwait(false);
        var ownCards = await db.Set<Scorecard>().AsNoTracking().Where(c => c.ApplicationId == applicationId && own.Contains(c.InterviewerEmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var isInterviewer = ownCards.Count > 0 && await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, cancellationToken).ConfigureAwait(false);
        if (!readsAll && !isInterviewer)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        if (!readsAll)
        {
            var blind = ownCards.Any(c => c.Blind);
            if (!ScorecardRules.MaySeeOthers(blind, false, ownCards.All(c => c.Status == "submitted")))
            {
                return PeopleResult.Forbidden(PipelineErrors.BlindHidden);
            }
        }

        var cards = await db.Set<Scorecard>().AsNoTracking().Where(c => c.ApplicationId == applicationId && c.Status == "submitted").OrderBy(c => c.SubmittedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = cards.Select(c => c.Id).ToList();
        var scores = await db.Set<ScorecardScore>().AsNoTracking().Where(s => ids.Contains(s.ScorecardId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => cards.Select(c => c.InterviewerEmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var submitted = cards.Select(c => new SubmittedCard(c.InterviewerEmploymentId, c.Overall ?? 0, c.Recommendation ?? string.Empty,
            scores.Where(s => s.ScorecardId == c.Id).ToDictionary(s => s.CompetencyCode, s => s.Rating, StringComparer.Ordinal))).ToList();
        var aggregate = ScorecardRules.Aggregate(submitted);
        var items = cards.Select(c => new JsonObject
        {
            ["id"] = c.Id,
            ["interviewId"] = c.InterviewId,
            ["employeeNo"] = numbers.GetValueOrDefault(c.InterviewerEmploymentId),
            ["mine"] = own.Contains(c.InterviewerEmploymentId),
            ["recommendation"] = c.Recommendation,
            ["overall"] = c.Overall,
            ["comment"] = c.Comment,
            ["submittedAt"] = c.SubmittedAt,
            ["ratings"] = new JsonArray([.. scores.Where(s => s.ScorecardId == c.Id).OrderBy(s => s.CompetencyCode).Select(s => (JsonNode)new JsonObject { ["competency"] = s.CompetencyCode, ["rating"] = s.Rating, ["comment"] = s.Comment })]),
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            applicationId,
            aggregate = AggregateJson(aggregate),
            outstanding = await db.Set<Scorecard>().AsNoTracking().CountAsync(c => c.ApplicationId == applicationId && c.Status == "draft", cancellationToken).ConfigureAwait(false),
            items,
        });
    }

    public async Task<PeopleResult> CompareAsync(CompareQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsReadAll, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var posting = await db.Set<JobPosting>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == query.PostingId, cancellationToken).ConfigureAwait(false);
        if (posting is null || !await scope.AllowsActionAsync(posting, JobPostingAccess.Scope, RecruitmentPermissions.ScorecardsReadAll, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, posting.Id, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var apps = await scope.ApplyAsync(db.Set<JobApplication>().AsNoTracking().Where(a => a.PostingId == query.PostingId), ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (query.Applications is { Count: > 0 } wanted)
        {
            apps = apps.Where(a => wanted.Contains(a.Id));
        }

        var list = await apps.OrderByDescending(a => a.SubmittedAt).Take(12).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (list.Count == 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { items = Array.Empty<object>() });
        }

        var ids = list.Select(a => a.Id).ToList();
        var cards = await db.Set<Scorecard>().AsNoTracking().Where(c => ids.Contains(c.ApplicationId) && c.Status == "submitted").ToListAsync(cancellationToken).ConfigureAwait(false);
        var cardIds = cards.Select(c => c.Id).ToList();
        var scores = await db.Set<ScorecardScore>().AsNoTracking().Where(s => cardIds.Contains(s.ScorecardId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FieldAccessMap>? access = null;
        Dictionary<Guid, Candidate> candidates = [];
        if (await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(posting, JobPostingAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false))
        {
            var candidateIds = list.Select(a => a.CandidateId).ToList();
            candidates = await db.Set<Candidate>().AsNoTracking().Where(c => candidateIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken).ConfigureAwait(false);
            var plan = await fields.PlanAsync(CandidateAccess.Fields, ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
            access = await plan.ResolveAsync(list, Source, cancellationToken).ConfigureAwait(false);
        }

        var shown = new List<JsonObject>();
        var shownAccess = new List<FieldAccessMap>();
        var items = new List<JsonObject>();
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var mine = cards.Where(c => c.ApplicationId == a.Id).ToList();
            var aggregate = ScorecardRules.Aggregate([.. mine.Select(c => new SubmittedCard(c.InterviewerEmploymentId, c.Overall ?? 0, c.Recommendation ?? string.Empty,
                scores.Where(s => s.ScorecardId == c.Id).ToDictionary(s => s.CompetencyCode, s => s.Rating, StringComparer.Ordinal)))]);
            var item = new JsonObject { ["applicationId"] = a.Id, ["status"] = a.Status, ["stageId"] = a.StageId, ["aggregate"] = AggregateJson(aggregate) };
            if (access is not null && candidates.TryGetValue(a.CandidateId, out var candidate))
            {
                var person = FieldShaping.Shape(new JsonObject { ["id"] = candidate.Id, ["firstName"] = candidate.FirstName, ["lastName"] = candidate.LastName }, CandidateAccess.Fields, access[i]);
                shown.Add(person);
                shownAccess.Add(access[i]);
                item["candidate"] = person;
            }

            items.Add(item);
        }

        if (shown.Count > 0 && FieldShaping.SensitiveShown(shown, CandidateAccess.Fields, shownAccess) is { Count: > 0 } fieldsShown)
        {
            await accessLog.RecordAsync(CandidateAccess.Fields.Resource, null, fieldsShown, "view", shown.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    // ------------------------------------------------------------------ helpers

    private async Task<List<Guid>> OwnEmploymentsAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The refusal when the caller applied for the posting of this application themselves (R-3959).</summary>
    private async Task<PeopleResult?> OwnPostingAsync(Guid applicationId, CancellationToken ct) =>
        await OwnApplications.RefusalAsync(db, await db.Set<JobApplication>().AsNoTracking().Where(a => a.Id == applicationId).Select(a => a.PostingId).FirstOrDefaultAsync(ct).ConfigureAwait(false), actor.UserId, ct).ConfigureAwait(false);

    private async Task<bool> ReadsAllAsync(JobApplication application, CancellationToken ct) =>
        await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsReadAll, ct).ConfigureAwait(false)
        && await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, ct).ConfigureAwait(false)
        && await scope.AllowsActionAsync(application, ApplicationAccess.Scope, RecruitmentPermissions.ScorecardsReadAll, Source, ct).ConfigureAwait(false);

    /// <summary>The refusal (or null) of reading a card that is not the caller's: a reader of all scores in scope, or an interviewer of the application the blind rule lets through.</summary>
    private async Task<PeopleResult?> MayReadOthersAsync(Scorecard card, List<Guid> own, CancellationToken ct)
    {
        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == card.ApplicationId, ct).ConfigureAwait(false);
        if (application is null)
        {
            return PeopleResult.NotFound;
        }

        if (await ReadsAllAsync(application, ct).ConfigureAwait(false))
        {
            return null;
        }

        var ownCards = await db.Set<Scorecard>().AsNoTracking().Where(c => c.ApplicationId == card.ApplicationId && own.Contains(c.InterviewerEmploymentId)).ToListAsync(ct).ConfigureAwait(false);
        if (ownCards.Count == 0 || !await permissions.HasPermissionAsync(RecruitmentPermissions.ScorecardsSubmit, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return ScorecardRules.MaySeeOthers(ownCards.Any(c => c.Blind), false, ownCards.All(c => c.Status == "submitted")) ? null : PeopleResult.Forbidden(PipelineErrors.BlindHidden);
    }

    /// <summary>After a card is submitted: the application's score summary, then the stage's automatic rejection when the pipeline switched it on. Saves.</summary>
    private async Task<bool> AfterSubmitAsync(Guid applicationId, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", ct).ConfigureAwait(false);
        var application = await db.Set<JobApplication>().FirstAsync(a => a.Id == applicationId, ct).ConfigureAwait(false);
        var overalls = await db.Set<Scorecard>().AsNoTracking().Where(c => c.ApplicationId == applicationId && c.Status == "submitted").Select(c => c.Overall ?? 0).ToListAsync(ct).ConfigureAwait(false);
        var average = overalls.Count == 0 ? 0 : decimal.Round(overalls.Average(), 4, MidpointRounding.AwayFromZero);
        application.ScoreSummary = RecruitmentSupport.Doc(new { count = overalls.Count, average = average.ToString("0.####", CultureInfo.InvariantCulture) });
        EmploymentApplier.Bump(application, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var rejected = await flow.AutoRejectAsync(application, ct).ConfigureAwait(false);
        if (rejected)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return rejected;
    }

    private async Task<JsonObject> CardJsonAsync(Scorecard card, CancellationToken ct)
    {
        var template = await db.Set<ScorecardTemplate>().AsNoTracking().FirstAsync(t => t.Id == card.TemplateId, ct).ConfigureAwait(false);
        var scores = await db.Set<ScorecardScore>().AsNoTracking().Where(s => s.ScorecardId == card.Id).OrderBy(s => s.CompetencyCode).ToListAsync(ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["id"] = card.Id,
            ["applicationId"] = card.ApplicationId,
            ["interviewId"] = card.InterviewId,
            ["status"] = card.Status,
            ["blind"] = card.Blind,
            ["recommendation"] = card.Recommendation,
            ["comment"] = card.Comment,
            ["overall"] = card.Overall,
            ["submittedAt"] = card.SubmittedAt,
            ["rowVersion"] = card.RowVersion,
            ["template"] = TemplateJson(template),
            ["ratings"] = new JsonArray([.. scores.Select(s => (JsonNode)new JsonObject { ["competency"] = s.CompetencyCode, ["rating"] = s.Rating, ["comment"] = s.Comment })]),
        };
    }

    private static void Apply(ScorecardTemplate row, TemplateWrite write, Dictionary<string, string[]> errors, bool creating)
    {
        if (creating || write.Name is not null)
        {
            if (PipelineService.Name(write.Name) is { } name)
            {
                row.NameI18n = name;
            }
            else
            {
                errors["name"] = [creating && write.Name is null ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
            }
        }

        if (creating || write.Competencies is not null)
        {
            if (ScorecardRules.ParseCompetencies(write.Competencies) is null)
            {
                errors["competencies"] = [PipelineErrors.TemplateInvalid];
            }
            else
            {
                row.Competencies = JsonDocument.Parse(write.Competencies!.Value.GetRawText());
            }
        }

        if (creating || write.ScaleMin is not null || write.ScaleMax is not null)
        {
            var min = write.ScaleMin ?? row.ScaleMin;
            var max = write.ScaleMax ?? row.ScaleMax;
            if (!ScorecardRules.ValidScale(min, max))
            {
                errors["scale"] = [PipelineErrors.TemplateInvalid];
            }
            else
            {
                row.ScaleMin = min;
                row.ScaleMax = max;
            }
        }
    }

    internal static TemplateRule TemplateRule(ScorecardTemplate t) =>
        new(ScorecardRules.ParseCompetencies(t.Competencies.RootElement) ?? [], t.ScaleMin, t.ScaleMax);

    private static JsonObject TemplateJson(ScorecardTemplate t) => new()
    {
        ["id"] = t.Id,
        ["companyId"] = t.CompanyId,
        ["code"] = t.Code,
        ["name"] = JsonNode.Parse(t.NameI18n.RootElement.GetRawText()),
        ["competencies"] = JsonNode.Parse(t.Competencies.RootElement.GetRawText()),
        ["scaleMin"] = t.ScaleMin,
        ["scaleMax"] = t.ScaleMax,
        ["rowVersion"] = t.RowVersion,
    };

    private static JsonObject AggregateJson(ScoreAggregate a) => new()
    {
        ["count"] = a.Count,
        ["average"] = a.Average,
        ["spread"] = a.Spread,
        ["byCompetency"] = new JsonObject(a.ByCompetency.Select(x => new KeyValuePair<string, JsonNode?>(x.Key, JsonValue.Create(x.Value)))),
        ["recommendations"] = new JsonObject(a.Recommendations.Select(x => new KeyValuePair<string, JsonNode?>(x.Key, JsonValue.Create(x.Value)))),
    };
}
