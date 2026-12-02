using System.Text.Json;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Infrastructure.Forms;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

internal sealed partial class ReviewService
{
    /// <summary>The caller's own assignment: the reviewer is one of the caller's employments. Anything else is "not found", whatever the data scope (a rater needs no scope over the person reviewed).</summary>
    private async Task<(ReviewAssignment? Assignment, ReviewParticipant? Participant, ReviewCycle? Cycle, PeopleResult? Failure)> MineAsync(Guid assignmentId, bool tracked, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.Respond, ct).ConfigureAwait(false))
        {
            return (null, null, null, PeopleResult.Forbidden());
        }

        var query = tracked ? db.Set<ReviewAssignment>() : db.Set<ReviewAssignment>().AsNoTracking();
        var a = await query.FirstOrDefaultAsync(x => x.Id == assignmentId, ct).ConfigureAwait(false);
        if (a is null || a.Status is "proposed" or "cancelled" || !await IsMineAsync(a.ReviewerEmploymentId, ct).ConfigureAwait(false))
        {
            return (null, null, null, PeopleResult.NotFound);
        }

        var p = await (tracked ? db.Set<ReviewParticipant>() : db.Set<ReviewParticipant>().AsNoTracking()).FirstAsync(x => x.Id == a.ParticipantId, ct).ConfigureAwait(false);
        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, ct).ConfigureAwait(false);
        return (a, p, cycle, null);
    }

    public async Task<PeopleResult> InboxAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.Respond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = await (from a in db.Set<ReviewAssignment>().AsNoTracking()
                          join p in db.Set<ReviewParticipant>().AsNoTracking() on a.ParticipantId equals p.Id
                          join c in db.Set<ReviewCycle>().AsNoTracking() on p.CycleId equals c.Id
                          where mine.Contains(a.ReviewerEmploymentId) && (a.Status == "pending" || a.Status == "submitted" || a.Status == "declined") && p.Status != PerformanceStatus.Excluded && c.Status != PerformanceStatus.Draft
                          orderby c.PeriodStart descending, a.DueDate
                          select new { a, p, c }).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync([.. rows.Select(r => r.p.EmploymentId)], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r => new
            {
                assignmentId = r.a.Id, reviewType = r.a.ReviewType, status = r.a.Status, dueDate = r.a.DueDate, cycleId = r.c.Id, cycleName = r.c.Name, cycleStatus = r.c.Status,
                answerable = r.a.Status == "pending" && AnsweringCycle.Contains(r.c.Status), isAnonymous = r.a.IsAnonymous,
                subject = new { employmentId = r.p.EmploymentId, employeeNo = people.GetValueOrDefault(r.p.EmploymentId)?.No, name = people.GetValueOrDefault(r.p.EmploymentId)?.Name },
            }).ToList(),
        });
    }

    public async Task<PeopleResult> FormAsync(Guid assignmentId, CancellationToken cancellationToken)
    {
        var (peek, _, _, failure) = await MineAsync(assignmentId, false, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return failure!;
        }

        return await InTransactionAsync(null, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.review_form:" + assignmentId.ToString("D")}, 0))", cancellationToken).ConfigureAwait(false);
            var (a, p, cycle, fail) = await MineAsync(assignmentId, true, cancellationToken).ConfigureAwait(false);
            if (a is null)
            {
                return fail!;
            }

            FormResponse? response = a.FormResponseId is { } rid ? await db.Set<FormResponse>().FirstAsync(r => r.Id == rid, cancellationToken).ConfigureAwait(false) : null;
            var open = a.Status == "pending" && AnsweringCycle.Contains(cycle!.Status);
            if (response is null)
            {
                if (!open)
                {
                    return PeopleResult.Conflict(ReviewRules.ReviewNotOpen);
                }

                var form = await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == cycle!.FormId && f.CompanyId == a.CompanyId, cancellationToken).ConfigureAwait(false);
                if (form?.ActiveVersionId is not { } versionId)
                {
                    return PeopleResult.Conflict(ReviewRules.FormNotReady);
                }

                var now = clock.UtcNow;
                response = new FormResponse
                {
                    Id = Guid.CreateVersion7(now), CompanyId = a.CompanyId, FormVersionId = versionId, SubjectEmploymentId = p!.EmploymentId, RespondentEmploymentId = a.ReviewerEmploymentId,
                    ContextType = FormValues.ContextReview, ContextId = a.Id, Answers = JsonDocument.Parse("{}"), Status = "draft",
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                db.Add(response);
                a.FormResponseId = response.Id;
                EmploymentApplier.Bump(a, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var (schema, version, definition) = await SchemaOfAsync(response.FormVersionId, cancellationToken).ConfigureAwait(false);
            if (schema is null || version is null || definition is null)
            {
                return PeopleResult.Conflict(ReviewRules.FormNotReady);
            }

            var role = ReviewRules.RoleOf(a.ReviewType);
            var subject = (await PeopleAsync([p!.EmploymentId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(p.EmploymentId);
            return new PeopleResult(PeopleOutcome.Done, Body: new
            {
                assignmentId = a.Id, reviewType = a.ReviewType, status = a.Status, isAnonymous = a.IsAnonymous, dueDate = a.DueDate, cycleName = cycle!.Name,
                subject = new { employeeNo = subject?.No, name = subject?.Name },
                canEdit = open && response.Status == "draft", rowVersion = response.RowVersion, responseStatus = response.Status,
                answers = FormRules.ReduceAnswers(schema, [role], response.Answers.RootElement),
                form = FormService.View(definition, version, schema, [role]),
            });
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(ReviewAssignment? A, ReviewParticipant? P, FormResponse? R, FormSchemaDocument? Schema, PeopleResult? Failure)> OpenDraftAsync(Guid assignmentId, CancellationToken ct)
    {
        var (a, p, cycle, failure) = await MineAsync(assignmentId, true, ct).ConfigureAwait(false);
        if (a is null)
        {
            return (null, null, null, null, failure);
        }

        if (a.Status == "submitted")
        {
            return (null, null, null, null, PeopleResult.Conflict(ReviewRules.AlreadySubmitted));
        }

        if (a.Status != "pending" || !AnsweringCycle.Contains(cycle!.Status))
        {
            return (null, null, null, null, PeopleResult.Conflict(ReviewRules.ReviewNotOpen));
        }

        var response = a.FormResponseId is { } rid ? await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == rid, ct).ConfigureAwait(false) : null;
        if (response is null || response.Status != "draft")
        {
            return (null, null, null, null, PeopleResult.Conflict(ReviewRules.ReviewNotOpen));
        }

        var (schema, _, _) = await SchemaOfAsync(response.FormVersionId, ct).ConfigureAwait(false);
        return schema is null ? (null, null, null, null, PeopleResult.Conflict(ReviewRules.FormNotReady)) : (a, p, response, schema, null);
    }

    private static Dictionary<string, string[]> ToFields(IEnumerable<FormIssue> issues) =>
        issues.GroupBy(i => i.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(i => i.Key).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    public async Task<PeopleResult> SaveAnswersAsync(Guid assignmentId, ReviewAnswersInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (peek, _, _, failure) = await MineAsync(assignmentId, false, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return failure!;
        }

        return await InTransactionAsync(null, async () =>
        {
            var (a, _, response, schema, fail) = await OpenDraftAsync(assignmentId, cancellationToken).ConfigureAwait(false);
            if (a is null)
            {
                return fail!;
            }

            if (input.RowVersion is not { } expected)
            {
                return PeopleResult.Invalid(PersonService.RowVersionRequired);
            }

            if (response!.RowVersion != expected)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            var roles = new[] { ReviewRules.RoleOf(a.ReviewType) };
            var issues = FormRules.CheckAnswers(schema!, roles, input.Answers, submit: false);
            if (issues.Count > 0)
            {
                return PeopleResult.Fields(ToFields(issues));
            }

            var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (response.Answers.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in response.Answers.RootElement.EnumerateObject())
                {
                    merged[p.Name] = p.Value.Clone();
                }
            }

            foreach (var p in input.Answers.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null))
            {
                merged[p.Name] = p.Value.Clone();
            }

            response.Answers = JsonSerializer.SerializeToDocument(merged);
            response.Score = FormRules.Score(schema!, roles, response.Answers.RootElement);
            EmploymentApplier.Bump(response, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { assignmentId = a.Id, status = a.Status, rowVersion = response.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(Guid assignmentId, CancellationToken cancellationToken)
    {
        var (peek, _, peekCycle, failure) = await MineAsync(assignmentId, false, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return failure!;
        }

        return await InTransactionAsync(peekCycle!.Id, async () =>
        {
            var (a, p, response, schema, fail) = await OpenDraftAsync(assignmentId, cancellationToken).ConfigureAwait(false);
            if (a is null)
            {
                return fail!;
            }

            var roles = new[] { ReviewRules.RoleOf(a.ReviewType) };
            var issues = FormRules.CheckAnswers(schema!, roles, response!.Answers.RootElement, submit: true);
            if (issues.Count > 0)
            {
                return PeopleResult.Fields(ToFields(issues));
            }

            var now = clock.UtcNow;
            response.Status = "submitted";
            response.SubmittedAt = now;
            response.Score = FormRules.Score(schema!, roles, response.Answers.RootElement);
            EmploymentApplier.Bump(response, now, actor.UserId);
            a.Status = "submitted";
            EmploymentApplier.Bump(a, now, actor.UserId);
            var next = ReviewRules.StatusAfterSubmit(p!.Status, a.ReviewType);
            if (next != p.Status && p.Status != PerformanceStatus.Excluded)
            {
                p.Status = next;
                EmploymentApplier.Bump(p, now, actor.UserId);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: new { assignmentId = a.Id, status = a.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DeclineAsync(Guid assignmentId, ReviewDeclineInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (peek, _, peekCycle, failure) = await MineAsync(assignmentId, false, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return failure!;
        }

        return await InTransactionAsync(peekCycle!.Id, async () =>
        {
            var (a, _, cycle, fail) = await MineAsync(assignmentId, true, cancellationToken).ConfigureAwait(false);
            if (a is null)
            {
                return fail!;
            }

            if (a.Status != "pending" || a.ReviewType == "self" || !OpenCycle.Contains(cycle!.Status))
            {
                return PeopleResult.Conflict(ReviewRules.ReviewNotOpen);
            }

            if (Trimmed(input.Reason) is { Length: > ReviewRules.MaxText })
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PerformanceRules.TextTooLong] });
            }

            a.Status = "declined";
            a.DeclineReason = Trimmed(input.Reason);
            EmploymentApplier.Bump(a, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { assignmentId = a.Id, status = a.Status });
        }, cancellationToken).ConfigureAwait(false);
    }
}
