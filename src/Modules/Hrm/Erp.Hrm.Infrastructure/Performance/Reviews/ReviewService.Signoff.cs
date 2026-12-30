using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

internal sealed partial class ReviewService
{
    public async Task<PeopleResult> RequestSignoffAsync(Guid participantId, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.RequestSignoff, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (peek is null)
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var p = await db.Set<ReviewParticipant>().FirstAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
            if (!await scope.AllowsAsync(p, ReviewParticipantAccess.Scope, "signoff", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            // Nobody signs off their own review (FR-XM-32): the person reviewed never asks for it, and the kernel never lets them decide it.
            if (await IsAboutMeAsync(p.EmploymentId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden();
            }

            var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstAsync(c => c.Id == p.CycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            if (!AnsweringCycle.Contains(cycle.Status) || p.Status == PerformanceStatus.Excluded)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleNotOpen);
            }

            if (p.SignedOffAt is not null)
            {
                return PeopleResult.Conflict(ReviewRules.SignedOff);
            }

            if (p.SignoffInstanceId is not null)
            {
                return PeopleResult.Conflict(ReviewRules.SignoffWaiting);
            }

            if (rowVersion is { } expected && expected != p.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            var manager = (await AnswersAsync(p.Id, "manager", cancellationToken).ConfigureAwait(false)).Where(x => x.Response.Score is not null).OrderBy(x => x.Response.SubmittedAt).FirstOrDefault();
            if (manager.Response is null)
            {
                return PeopleResult.Conflict(ReviewRules.NothingToSign);
            }

            var subject = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == p.EmploymentId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(p.CompanyId.ToString()),
                ["employment"] = JsonSerializer.SerializeToElement(subject.Id.ToString()),
                ["employee_no"] = JsonSerializer.SerializeToElement(subject.EmployeeNo),
                ["cycle"] = JsonSerializer.SerializeToElement(cycle.Name),
            };
            if (subject.UserRef is { } user)
            {
                values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
            }

            var transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            WorkflowStarted started;
            try
            {
                started = await workflow.StartAsync(new WorkflowStartRequest(ReviewEvents.SignoffDocumentType, p.Id, p.CompanyId, subject.UserRef is { } u ? [u] : [], values), transaction, cancellationToken).ConfigureAwait(false);
            }
            catch (WorkflowException ex) when (ex.ErrorKey == "errors.workflow.request_open")
            {
                started = await workflow.ResubmitAsync(ReviewEvents.SignoffDocumentType, p.Id, values, transaction, cancellationToken).ConfigureAwait(false);
            }

            p.SignoffRequestedAt = now;
            p.SignoffInstanceId = started.InstanceId;
            EmploymentApplier.Bump(p, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { participantId = p.Id, instanceId = started.InstanceId });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AcknowledgeAsync(Guid participantId, ReviewAcknowledgeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(ReviewPermissions.Acknowledge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewParticipant>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await IsMineAsync(peek.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(peek.CycleId, async () =>
        {
            var p = await db.Set<ReviewParticipant>().FirstAsync(x => x.Id == participantId, cancellationToken).ConfigureAwait(false);
            if (p.SignedOffAt is null)
            {
                return PeopleResult.Conflict(ReviewRules.NotSignedOff);
            }

            if (p.AcknowledgedAt is not null)
            {
                return PeopleResult.Conflict(ReviewRules.AlreadyAcknowledged);
            }

            if (Trimmed(input.Comment) is { Length: > ReviewRules.MaxText })
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["comment"] = [PerformanceRules.TextTooLong] });
            }

            var now = clock.UtcNow;
            p.AcknowledgedAt = now;
            p.AcknowledgementComment = Trimmed(input.Comment);
            EmploymentApplier.Bump(p, now, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { participantId = p.Id, acknowledgedAt = now });
        }, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ outcomes (contracts and events only: nothing here changes pay)

    public async Task<PeopleResult> SetOutcomeRulesAsync(Guid cycleId, OutcomeRulesInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await IsHrAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, ReviewCycleAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false) || !await IsHrOfAsync(peek, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await InTransactionAsync(cycleId, async () =>
        {
            var cycle = await db.Set<ReviewCycle>().FirstAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
            if (cycle.Status == PerformanceStatus.Closed)
            {
                return PeopleResult.Conflict(PerformanceRules.CycleClosed);
            }

            if (input.RowVersion is { } expected && expected != cycle.RowVersion)
            {
                return PeopleResult.Conflict(Erp.Hrm.Infrastructure.People.PersonService.Concurrency);
            }

            var (bands, error) = ReviewRules.ParseOutcomeRules(input.Rules);
            if (bands is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["rules"] = [error!] });
            }

            cycle.OutcomeRules = bands.Count == 0 ? null : JsonDocument.Parse(ReviewRules.OutcomeRulesJson(bands));
            EmploymentApplier.Bump(cycle, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { cycleId = cycle.Id, bands = bands.Count, rowVersion = cycle.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OutcomesAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ReadOutcomes, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var cycle = await db.Set<ReviewCycle>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken).ConfigureAwait(false);
        if (cycle is null || !await scope.AllowsActionAsync(cycle, ReviewCycleAccess.Scope, ReviewPermissions.ReadOutcomes, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var items = await BuildOutcomesAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId), cancellationToken).ConfigureAwait(false);
        var bands = ReviewRules.ParseOutcomeRules(cycle.OutcomeRules?.RootElement).Bands ?? [];
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            cycle = CycleHead(cycle),
            rulesSet = bands.Count > 0,
            bands = bands.Select(b => new { minScore = b.Min, maxScore = b.Max, suggestion = b.Suggestion }).ToList(),
            items = items.Select(o => new
            {
                participantId = o.ParticipantId, employmentId = o.EmploymentId, finalRating = o.FinalRating, finalScore = o.FinalScore, suggestion = o.Suggestion, eligible = o.Eligible,
                notEligibleReason = o.NotEligibleReason, signedOffAt = o.SignedOffAt,
            }).ToList(),
        });
    }

    async Task<IReadOnlyList<ReviewOutcome>> IReviewOutcomes.ForCycleAsync(Guid cycleId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ReadOutcomes, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        return await BuildOutcomesAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.CycleId == cycleId), cancellationToken).ConfigureAwait(false);
    }

    async Task<IReadOnlyList<ReviewOutcome>> IReviewOutcomes.ForEmploymentAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ReviewPermissions.ReadOutcomes, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var list = await BuildOutcomesAsync(db.Set<ReviewParticipant>().AsNoTracking().Where(p => p.EmploymentId == employmentId), cancellationToken).ConfigureAwait(false);
        return [.. list.OrderByDescending(o => o.SignedOffAt)];
    }

    private async Task<IReadOnlyList<ReviewOutcome>> BuildOutcomesAsync(IQueryable<ReviewParticipant> source, CancellationToken ct)
    {
        var scoped = await scope.ApplyAsync(source.Where(p => p.SignedOffAt != null && p.FinalScore != null), ReviewParticipantAccess.Scope, "outcomes", Source, ct).ConfigureAwait(false);
        var rows = await (from p in scoped
                          join c in db.Set<ReviewCycle>().AsNoTracking() on p.CycleId equals c.Id
                          join e in db.Set<Employment>().AsNoTracking() on p.EmploymentId equals e.Id
                          orderby p.SignedOffAt, p.Id
                          select new { p, c, e.Status }).Take(1000).ToListAsync(ct).ConfigureAwait(false);
        var result = new List<ReviewOutcome>();
        foreach (var r in rows)
        {
            var bands = ReviewRules.ParseOutcomeRules(r.c.OutcomeRules?.RootElement).Bands ?? [];
            var score = r.p.FinalScore!.Value;
            var suggestion = ReviewRules.SuggestionFor(score, bands);
            var (eligible, reason) = ReviewRules.Eligibility(r.Status, suggestion);
            result.Add(new ReviewOutcome(r.p.Id, r.c.Id, r.p.CompanyId, r.p.EmploymentId, r.c.Name, r.p.FinalRating ?? string.Empty, score, suggestion, eligible, reason, r.p.SignedOffAt!.Value));
        }

        return result;
    }
}
