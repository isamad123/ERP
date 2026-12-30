using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Forms;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

internal sealed partial class ReviewService
{
    /// <summary>
    /// The results of one person's review as the caller may see them (slice S1.49b Build items 6 and 8; CR-113, Q4). The person reviewed sees nothing until the review is signed off; their line manager and HR
    /// see the answers as they come in. Self, manager and skip-level answers are named; peer and 360 answers come only as combined numbers and comments once nobody of that kind is still asked (R-3571) and at least <c>hrm.prf.min_respondents</c> people answered,
    /// and before that nothing from those raters is shown (no score, no comment, not even how many answered). Ratings follow field security: a caller who may not open the personal fields sees none.
    /// </summary>
    public async Task<PeopleResult> ResultsAsync(Guid participantId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PerformancePermissions.ReadParticipants, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var p = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (p is null || !await scope.AllowsAsync(p, ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, cancellationToken).ConfigureAwait(false);
        var subjectIsMe = await IsAboutMeAsync(p.EmploymentId, cancellationToken).ConfigureAwait(false);
        var released = p.SignedOffAt is not null;
        var people = await PeopleAsync([p.EmploymentId], cancellationToken).ConfigureAwait(false);
        var subject = new { employmentId = p.EmploymentId, employeeNo = people.GetValueOrDefault(p.EmploymentId)?.No, name = people.GetValueOrDefault(p.EmploymentId)?.Name };
        if (subjectIsMe && !released)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { participantId = p.Id, released = false, status = p.Status, cycle = CycleHead(cycle), subject, subjectIsMe });
        }

        // The row is judged by the roles whose data scope covers it (R-534 review H1): merging every role of the company let the employee role (scope own,
        // no field rule) reopen the ratings that another role of the caller (the auditor's) hides.
        var ratingPlan = await fields.PlanAsync(ReviewParticipantAccess.Fields, ReviewParticipantAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var canRating = (await ratingPlan.ResolveAsync([p], Source, cancellationToken).ConfigureAwait(false))[0].Of("final_rating") >= FieldAccessLevel.ReadOnly;
        var min = await MinRespondentsAsync(p.CompanyId, cancellationToken).ConfigureAwait(false);
        var definition = await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == cycle.FormId, cancellationToken).ConfigureAwait(false);
        var versionId = (await db.Set<ReviewAssignment>().AsNoTracking().Where(a => a.ParticipantId == p.Id && a.FormResponseId != null)
            .Join(db.Set<FormResponse>().AsNoTracking(), a => a.FormResponseId, r => r.Id, (a, r) => r.FormVersionId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)) is { } v && v != Guid.Empty ? v : definition?.ActiveVersionId;
        (FormSchemaDocument? Schema, FormVersion? Version, FormDefinition? Form) forms = versionId is { } id ? await SchemaOfAsync(id, cancellationToken).ConfigureAwait(false) : (null, null, null);
        var groups = new List<object>();
        decimal? managerScore = null;
        if (forms.Schema is { } schema)
        {
            foreach (var type in ReviewRules.Types.Where(t => cycle.ReviewTypes.Contains(t)))
            {
                // Read before the answers: whoever is finished here has their answer in the list below, so the combined result is the whole one (R-3571).
                var statuses = await db.Set<ReviewAssignment>().AsNoTracking().Where(a => a.ParticipantId == p.Id && a.ReviewType == type).Select(a => a.Status).ToListAsync(cancellationToken).ConfigureAwait(false);
                var answers = await AnswersAsync(p.Id, type, cancellationToken).ConfigureAwait(false);
                var shown = await ResponseAccessAsync([.. answers.Select(x => x.Response)], cancellationToken).ConfigureAwait(false);
                var canAnswers = shown.Values.All(v => v.Answers);
                var canScores = shown.Values.All(v => v.Score);
                if (type == "manager")
                {
                    managerScore = answers.OrderBy(x => x.Response.SubmittedAt).Where(x => shown[x.Response.Id].Score).Select(x => x.Response.Score).FirstOrDefault(s => s is not null);
                }

                if (ReviewRules.IsAnonymous(type))
                {
                    var invited = ReviewRules.InvitedShown(statuses, min);
                    var waiting = statuses.Exists(ReviewRules.StillAsked);
                    if (!ReviewRules.CombinedShown(waiting, answers.Count, min))
                    {
                        // While somebody is still asked, or below the minimum, nothing of these raters is returned: no score, no comment, not even the number who answered or how many are still asked.
                        groups.Add(new { reviewType = type, anonymous = true, withheld = true, waiting, invited, minRespondents = min });
                        continue;
                    }

                    await RecordShownAsync(p, cycle, type, cancellationToken).ConfigureAwait(false);
                    var aggregate = ReviewRules.Aggregate(schema, [.. answers.Select(x => FormRules.ReduceAnswers(schema, [FormRoles.Manager], x.Response.Answers.RootElement))], [.. answers.Select(x => x.Response.Score)]);
                    groups.Add(new
                    {
                        reviewType = type, anonymous = true, withheld = false, invited, answered = aggregate.Count, minRespondents = min, answersHidden = !canAnswers,
                        averageScore = canScores ? aggregate.AverageScore : null,
                        blocks = canAnswers ? aggregate.Blocks.Select(b => new { blockId = b.BlockId, kind = b.Kind, count = b.Count, average = b.Average, counts = b.Counts }).ToList() : null,
                        comments = canAnswers ? aggregate.Comments.Select(c => new { blockId = c.BlockId, text = c.Text }).ToList() : null,
                    });
                    continue;
                }

                var role = ReviewRules.RoleOf(type);
                var people2 = await PeopleAsync([.. answers.Select(x => x.Assignment.ReviewerEmploymentId)], cancellationToken).ConfigureAwait(false);
                groups.Add(new
                {
                    reviewType = type, anonymous = false,
                    items = answers.OrderBy(x => x.Response.SubmittedAt).Select(x => new
                    {
                        assignmentId = x.Assignment.Id, reviewerEmploymentId = x.Assignment.ReviewerEmploymentId, name = people2.GetValueOrDefault(x.Assignment.ReviewerEmploymentId)?.Name,
                        submittedAt = x.Response.SubmittedAt, score = shown[x.Response.Id].Score ? x.Response.Score : null, answersHidden = !shown[x.Response.Id].Answers,
                        answers = shown[x.Response.Id].Answers ? FormRules.ReduceAnswers(schema, [role], x.Response.Answers.RootElement) : (JsonElement?)null,
                    }).ToList(),
                });
            }
        }

        var seesProgress = !subjectIsMe;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            participantId = p.Id, released, status = p.Status, cycle = CycleHead(cycle), subject, subjectIsMe, minRespondents = min,
            form = forms.Schema is { } s && forms.Version is { } ver && forms.Form is { } form ? FormService.View(form, ver, s, FormRoles.All) : null,
            // The review's own rating never changes; the rating in force stands beside it, also for the person, without a word of why (B162, R-3871).
            final = released && canRating ? new { rating = p.FinalRating, score = p.FinalScore, inForce = (await RatingsInForce.OfAsync(db, db.Set<ReviewParticipant>().AsNoTracking().Where(x => x.Id == p.Id), cancellationToken).ConfigureAwait(false)).GetValueOrDefault(p.Id) } : null,
            managerScore = seesProgress ? managerScore : null,
            signoff = new { requestedAt = p.SignoffRequestedAt, waiting = p.SignoffInstanceId != null && p.SignedOffAt == null, signedOffAt = p.SignedOffAt, acknowledgedAt = p.AcknowledgedAt, comment = p.AcknowledgementComment, rowVersion = p.RowVersion },
            groups,
        });
    }

    /// <summary>
    /// Whether the caller may read the answers and the score of each response, judged row by row (R-534 review H1): only roles that grant <c>hrm.form_responses.respond</c>
    /// and whose data scope covers the response count. The caller reached the review through the participant's read scope, not the response's, so a response that no
    /// such role covers shows neither (the merged answer of all roles would let the employee role, scope own, open other people's answers).
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, (bool Answers, bool Score)>> ResponseAccessAsync(IReadOnlyList<FormResponse> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return new Dictionary<Guid, (bool, bool)>();
        }

        var ids = rows.Select(r => r.Id).ToList();
        var inScope = await scope.ApplyAsync(db.Set<FormResponse>().AsNoTracking().Where(r => ids.Contains(r.Id)), FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false);
        var covered = (await inScope.Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var plan = await fields.PlanAsync(FormResponseAccess.Fields, FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var result = new Dictionary<Guid, (bool, bool)>();
        for (var i = 0; i < rows.Count; i++)
        {
            result[rows[i].Id] = covered.Contains(rows[i].Id)
                ? (maps[i].Of("answers") >= FieldAccessLevel.ReadOnly, maps[i].Of("score") >= FieldAccessLevel.ReadOnly)
                : (false, false);
        }

        return result;
    }
}
