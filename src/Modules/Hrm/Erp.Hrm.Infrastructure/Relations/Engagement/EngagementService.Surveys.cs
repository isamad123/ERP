using Erp.Hrm.Application.Generated;
using Erp.BuildingBlocks.Application.Security;
using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

internal sealed partial class EngagementService
{
    private sealed record Question(string Code, string Text, string Type, List<(string Code, string Text)> Options);

    private static List<Question> QuestionsOf(JsonDocument questions) =>
    [
        .. questions.RootElement.EnumerateArray().Select(q => new Question(
            q.GetProperty("code").GetString()!, q.GetProperty("text").GetString()!, q.GetProperty("type").GetString()!,
            q.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array ? [.. o.EnumerateArray().Select(x => (x.GetProperty("code").GetString()!, x.GetProperty("text").GetString()!))] : [])),
    ];

    private static object Body(Survey s) => new
    {
        id = s.Id, companyId = s.CompanyId, kind = s.Kind, title = s.Title, status = s.Status, anonymous = s.Anonymous, opensOn = s.OpensOn, closesOn = s.ClosesOn, openedAt = s.OpenedAt,
        questions = QuestionsOf(s.Questions).Select(q => new { code = q.Code, text = q.Text, type = q.Type, options = q.Options.Select(o => new { code = o.Code, text = o.Text }) }),
        segmentRule = s.SegmentRule.RootElement.Clone(), breakdownBy = s.BreakdownBy, rowVersion = s.RowVersion,
    };

    public async Task<PeopleResult> SurveysAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.SurveysManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(companyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>()); // a company that is not the caller's answers like one with nothing in it
        }

        var rows = await (await InScopeAsync(db.Set<Survey>().AsNoTracking(), SurveyAccess.Scope, "manage", cancellationToken).ConfigureAwait(false)).Where(s => s.CompanyId == company).OrderByDescending(s => s.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.Id).ToList();
        var invites = await db.Set<SurveyInvite>().AsNoTracking().Where(i => ids.Contains(i.SurveyId)).GroupBy(i => i.SurveyId)
            .Select(g => new { Id = g.Key, Asked = g.Count(), Done = g.Count(i => i.CompletedOn != null) }).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(r => new { survey = Body(r), asked = invites.TryGetValue(r.Id, out var i) ? i.Asked : 0, completed = invites.TryGetValue(r.Id, out var j) ? j.Done : 0 }));
    }

    public async Task<PeopleResult> CreateSurveyAsync(SurveyWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.SurveysManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        var (error, draft) = await CheckSurveyAsync(company, write, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return PeopleResult.Invalid(error);
        }

        var now = Now();
        var row = new Survey { Id = Guid.CreateVersion7(now), CompanyId = company, Status = "draft", Anonymous = true, RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId };
        draft!(row);
        if (!await AllowedAsync(row, SurveyAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    /// <summary>What a survey must hold, for a new one and a corrected draft: the error, or what writes it onto the row.</summary>
    private async Task<(string? Error, Action<Survey>? Write)> CheckSurveyAsync(Guid company, SurveyWrite write, CancellationToken ct)
    {
        if (!(write.Anonymous ?? true))
        {
            return (NamedSurvey, null); // answers are never stored with a person (R-1552)
        }

        var title = Clean(write.Title, EngagementRules.MaxTitle);
        if (title is null || write.Kind is null || !EngagementRules.SurveyKinds.Contains(write.Kind))
        {
            return (TitleInvalid, null);
        }

        if (write.Questions is not { Count: > 0 and <= EngagementRules.MaxQuestions } questions)
        {
            return (QuestionsInvalid, null);
        }

        var stored = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var q in questions)
        {
            var code = q.Code?.Trim();
            var text = Clean(q.Text, 500);
            if (code is null || !CodePattern.IsMatch(code) || !seen.Add(code) || text is null || q.Type is null || !EngagementRules.QuestionTypes.Contains(q.Type))
            {
                return (QuestionsInvalid, null);
            }

            if (q.Type == "choice")
            {
                var options = Choices(q.Options);
                if (options is null)
                {
                    return (QuestionsInvalid, null);
                }

                stored.Add(new { code, text, type = q.Type, options = options.Select(o => new { code = o.Code, text = o.Text }) });
            }
            else
            {
                stored.Add(new { code, text, type = q.Type });
            }
        }

        var (rule, valid) = CheckRule(write.SegmentRule);
        if (!valid)
        {
            return (AudienceInvalid, null);
        }

        if (write.BreakdownBy is not null && !EngagementSupport.SegmentKeys.Contains(write.BreakdownBy))
        {
            return (ByInvalid, null);
        }

        var today = await TodayAsync(company, ct).ConfigureAwait(false);
        if (write.OpensOn is not { } opens || write.ClosesOn is not { } closes || closes < opens || closes < today)
        {
            return (ScheduleInvalid, null);
        }

        return (null, row =>
        {
            row.Kind = write.Kind;
            row.Title = title;
            row.Questions = JsonSerializer.SerializeToDocument(stored);
            row.SegmentRule = JsonSerializer.SerializeToDocument(rule);
            row.BreakdownBy = write.BreakdownBy;
            row.OpensOn = opens;
            row.ClosesOn = closes;
        });
    }

    public async Task<PeopleResult> UpdateSurveyAsync(Guid id, SurveyWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var (row, failure) = await DraftAsync<Survey>(id, EngagementPermissions.SurveysManage, SurveyAccess.Scope, s => s.Status, s => s.RowVersion, write.RowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        var (error, draft) = await CheckSurveyAsync(row.CompanyId, write, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return PeopleResult.Invalid(error);
        }

        draft!(row);
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        return await SaveDraftAsync(Body(row), cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DeleteSurveyAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        var (row, failure) = await DraftAsync<Survey>(id, EngagementPermissions.SurveysManage, SurveyAccess.Scope, s => s.Status, s => s.RowVersion, rowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        db.Remove(row);
        return await SaveDraftAsync(new { id }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OpenSurveyAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.SurveysManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Survey>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, SurveyAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var today = await TodayAsync(row.CompanyId, cancellationToken).ConfigureAwait(false);
        if (row.Status != "draft")
        {
            return PeopleResult.Conflict(NotDraft);
        }

        if (row.OpensOn > today || row.ClosesOn < today)
        {
            return PeopleResult.Invalid(ScheduleInvalid); // opened on its first day or later (R-1554)
        }

        var meet = await EngagementSupport.AudienceAsync(db, org, row.CompanyId, row.SegmentRule.RootElement, today, cancellationToken).ConfigureAwait(false);
        if (meet.Count == 0)
        {
            return PeopleResult.Invalid(NobodyAsked);
        }

        var now = Now();
        row.Status = "open";
        row.OpenedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        var users = await EngagementSupport.UsersAsync(db, meet.Select(a => a.EmploymentId).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var a in meet)
        {
            var user = users.GetValueOrDefault(a.EmploymentId);
            db.Add(new SurveyInvite { Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, SurveyId = id, EmploymentId = a.EmploymentId, UserId = user, RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId });
            if (user is { } u)
            {
                EngagementSupport.Notify(db, EngagementNames.SurveyInviteEvent, EngagementNames.SurveyAggregate, id, row.CompanyId, "/surveys/" + id.ToString("D"), u, now, actor.UserId);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    public async Task<PeopleResult> CloseSurveyAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.SurveysManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Survey>().FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, SurveyAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "open")
        {
            // one transaction from the row lock to the commit: an answer that arrives after the lock waits for it and is then refused, never left in the holds (second re-check S1)
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
            await EngagementClose.CloseSurveyAsync(db, row, Now(), actor.UserId, await keys.GetAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (row.Status != "closed")
        {
            return PeopleResult.Conflict(NotOpen);
        }

        return Done(Body(row));
    }

    public async Task<PeopleResult> MySurveysAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.SurveysRespond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return Done(Array.Empty<object>());
        }

        var today = await TodayAsync(own.CompanyId, cancellationToken).ConfigureAwait(false);
        var rows = await (from i in db.Set<SurveyInvite>().AsNoTracking()
                          join s in db.Set<Survey>().AsNoTracking() on i.SurveyId equals s.Id
                          where i.EmploymentId == own.Id && s.Status == "open" && s.ClosesOn >= today && s.OpensOn <= today
                          orderby s.ClosesOn
                          select new { Survey = s, i.CompletedOn }).Take(50).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(r => new { survey = Body(r.Survey), completed = r.CompletedOn is not null }));
    }

    public async Task<PeopleResult> RespondAsync(Guid id, SurveyAnswerWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.SurveysRespond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return PeopleResult.Invalid(EmploymentRequired);
        }

        var today = await TodayAsync(own.CompanyId, cancellationToken).ConfigureAwait(false);
        var survey = await db.Set<Survey>().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.CompanyId == own.CompanyId, cancellationToken).ConfigureAwait(false);
        var invite = survey is null ? null : await db.Set<SurveyInvite>().AsNoTracking().FirstOrDefaultAsync(i => i.SurveyId == id && i.EmploymentId == own.Id, cancellationToken).ConfigureAwait(false);
        if (survey is null || invite is null)
        {
            return PeopleResult.NotFound; // not asked: the same answer as a survey that does not exist
        }

        if (survey.Status != "open" || survey.OpensOn > today || survey.ClosesOn < today)
        {
            return PeopleResult.Conflict(NotOpen);
        }

        if (invite.CompletedOn is not null)
        {
            return PeopleResult.Conflict(AlreadyAnswered);
        }

        var answers = new Dictionary<string, object?>(StringComparer.Ordinal);
        var given = write.Answers ?? new Dictionary<string, JsonElement>();
        var questions = QuestionsOf(survey.Questions);
        if (given.Keys.Any(k => questions.All(q => q.Code != k)))
        {
            return PeopleResult.Invalid(AnswersInvalid);
        }

        foreach (var q in questions)
        {
            if (!given.TryGetValue(q.Code, out var v) || v.ValueKind == JsonValueKind.Null)
            {
                if (q.Type == "text")
                {
                    continue; // free text is optional
                }

                return PeopleResult.Invalid(AnswersInvalid);
            }

            switch (q.Type)
            {
                case "rating" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n is >= 1 and <= 5:
                    answers[q.Code] = n;
                    break;
                case "choice" when v.ValueKind == JsonValueKind.String && q.Options.Any(o => o.Code == v.GetString()):
                    answers[q.Code] = v.GetString();
                    break;
                case "text" when v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= 2000:
                    if (!string.IsNullOrWhiteSpace(v.GetString()))
                    {
                        answers[q.Code] = v.GetString()!.Trim();
                    }

                    break;
                default:
                    return PeopleResult.Invalid(AnswersInvalid);
            }
        }

        var who = await PolicyAttributeReader.OneAsync(db, own.Id, today, cancellationToken).ConfigureAwait(false);
        if (who is null)
        {
            return PeopleResult.Invalid(EmploymentRequired);
        }

        var now = Now();
        var stamp = EngagementRules.DayStamp(now);
        await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        // the survey row is held for share until this commit: a close by hand waits for it (or runs first and this is refused), so no sheet is left in the holds (R2)
        if (!await EngagementClose.LockOpenForAnswerAsync(db, "surveys", id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(NotOpen);
        }

        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        // completion first, conditionally (a parallel copy loses it), stamped with the day only: the exact time would pair the invite with its sheet (review S1.72c-2 H1)
        var done = await db.Set<SurveyInvite>().Where(i => i.Id == invite.Id && i.CompletedOn == null).ExecuteUpdateAsync(s => s.SetProperty(i => i.CompletedOn, today).SetProperty(i => i.UpdatedAt, stamp).SetProperty(i => i.UpdatedBy, PublicRequestActor.SystemUserId), cancellationToken).ConfigureAwait(false);
        if (done == 0)
        {
            return PeopleResult.Conflict(AlreadyAnswered);
        }

        // the sheet waits in the holding table until the survey closes (R-1566): a random id, the start of the day, the system as author, the one segment key, no person
        db.Add(new SurveyHold
        {
            Id = Guid.NewGuid(), CompanyId = own.CompanyId, SurveyId = id, Answers = HoldSeal.Seal(enc, JsonSerializer.Serialize(answers), HoldSeal.SheetBound(questions.Select(q => (q.Code, q.Type, q.Options.Select(o => o.Code)))), EngagementNames.SurveyHoldAnswersPurpose),
            Segment = HoldSeal.Seal(enc, JsonSerializer.Serialize(EngagementSupport.SegmentOf(who, survey.BreakdownBy)), HoldSeal.SegmentBound, EngagementNames.SurveyHoldSegmentPurpose), SubmittedOn = survey.OpensOn,
            RowVersion = 1, CreatedAt = HoldSeal.ConstantStamp(survey.OpensOn), CreatedBy = PublicRequestActor.SystemUserId, UpdatedAt = HoldSeal.ConstantStamp(survey.OpensOn), UpdatedBy = PublicRequestActor.SystemUserId,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { surveyId = id, completed = true });
    }
}
