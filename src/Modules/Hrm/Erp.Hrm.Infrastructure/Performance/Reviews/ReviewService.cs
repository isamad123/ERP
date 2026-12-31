using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Performance.Reviews;

/// <summary>
/// Reviews (slice S1.49b Build items 5 to 7; FR-HRM-PRF-04, PRF-09, GHR-02, FR-XM-32, CR-113). Each participant gets self, manager and skip-level reviews from the cycle (generated), and peers
/// proposed by the employee, approved by the manager or assigned by HR; every reviewer answers the cycle's form (S1.48) through their own inbox. Peer and 360 answers are anonymous: no read of this
/// service returns who rated, and their results are shown only as combined numbers and comments once at least <c>hrm.prf.min_respondents</c> people answered. A review is signed off through the approval
/// route <c>hrm.review_signoff</c> (nobody signs off their own review); the final score is the manager's weighted score, and a signed-off review is offered to other modules as an outcome through
/// <see cref="IReviewOutcomes"/> and the event <c>hrm.review.completed</c>, never as a change to pay.
/// </summary>
internal sealed partial class ReviewService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    EmploymentApplier applier,
    IWorkflowService workflow,
    ISettings settings,
    ICallerAccess caller) : IReviewService, IReviewOutcomes
{
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];
    private static readonly string[] OpenCycle = [PerformanceStatus.GoalSetting, PerformanceStatus.InProgress, PerformanceStatus.Reviewing];
    private static readonly string[] AnsweringCycle = [PerformanceStatus.InProgress, PerformanceStatus.Reviewing];

    private DbContextScopeSource Source => new(db);

    private async Task<PeopleResult> InTransactionAsync(Guid? lockOn, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                if (lockOn is { } id)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({PerformanceLock.Key(id)}, 0))", ct).ConfigureAwait(false);
                }

                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refused(pg);
        }
        catch (PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refused(pg);
        }
    }

    private static PeopleResult Refused(PostgresException pg) => pg.ConstraintName switch
    {
        "ck_review_assignments_not_self" => PeopleResult.Conflict(ReviewRules.ReviewerIsSubject),
        "ck_review_assignments_anonymity" => PeopleResult.Conflict(ReviewRules.TypeInvalid),
        "ck_review_cycle_closed" => PeopleResult.Conflict(PerformanceRules.CycleClosed),
        "ck_review_participants_signed_off" => PeopleResult.Conflict(ReviewRules.SignedOff),
        _ => PersonService.Refusal(pg),
    };

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private Task<int> MinRespondentsAsync(Guid companyId, CancellationToken ct) => MinRespondentsAsync(settings, companyId, ct);

    /// <summary>The smallest number of anonymous answers of a company (<c>hrm.prf.min_respondents</c>) as the rules hold to it; 0 while it is not set.</summary>
    internal static async Task<int> MinRespondentsAsync(ISettings settings, Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmPrfMinRespondents, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? ReviewRules.HeldMinimum(n) : 0;
    }

    private static DateTimeOffset? ShownAt(ReviewParticipant p, string reviewType) => reviewType == "peer" ? p.PeerShownAt : p.AllRoundShownAt;

    /// <summary>Keeps, before the answer leaves, when the combined result of an anonymous kind was first shown (R-3557). A signed-off review and a closed cycle ask nobody any more and take no change.</summary>
    private async Task RecordShownAsync(ReviewParticipant p, ReviewCycle cycle, string reviewType, CancellationToken ct)
    {
        if (ShownAt(p, reviewType) is not null || p.SignedOffAt is not null || !OpenCycle.Contains(cycle.Status))
        {
            return;
        }

        var kept = await InTransactionAsync(cycle.Id, async () =>
        {
            var row = await db.Set<ReviewParticipant>().FirstAsync(x => x.Id == p.Id, ct).ConfigureAwait(false);
            if (ShownAt(row, reviewType) is null && row.SignedOffAt is null && await db.Set<ReviewCycle>().AnyAsync(c => c.Id == cycle.Id && OpenCycle.Contains(c.Status), ct).ConfigureAwait(false))
            {
                var now = clock.UtcNow;
                row.PeerShownAt = reviewType == "peer" ? now : row.PeerShownAt;
                row.AllRoundShownAt = reviewType == "peer" ? row.AllRoundShownAt : now;
                EmploymentApplier.Bump(row, now, actor.UserId);
            }

            return new PeopleResult(PeopleOutcome.Done);
        }, ct).ConfigureAwait(false);
        if (kept.Outcome != PeopleOutcome.Done)
        {
            throw new InvalidOperationException("The combined result was not kept as shown.");
        }
    }

    /// <summary>Whether the review is about the person who is signed in, whatever employment of theirs it names: they decide nothing about it (FR-XM-32; X4, R-3892).</summary>
    private Task<bool> IsAboutMeAsync(Guid employmentId, CancellationToken ct) => OwnEmployment.IsAsync(db, employmentId, actor.UserId, ct);

    /// <summary>Whether the employment carries the caller's own sign-in: what a rater or the person reviewed does for themselves.</summary>
    private async Task<bool> IsMineAsync(Guid employmentId, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false);

    private async Task<bool> IsHrAsync(CancellationToken ct) => await permissions.HasPermissionAsync(PerformancePermissions.ManageCycles, ct).ConfigureAwait(false);

    /// <summary>Whether the caller is HR for the cycle's company: the right of a role for another company does not count (S1.84c, R-2600).</summary>
    private async Task<bool> IsHrOfAsync(ReviewCycle cycle, CancellationToken ct) =>
        await IsHrAsync(ct).ConfigureAwait(false) && await scope.AllowsAsync(cycle, ReviewCycleAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private sealed record Person(string No, string Name);

    private async Task<Dictionary<Guid, Person>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Domain.Generated.Person>().AsNoTracking() on e.PersonId equals p.Id
                          where employmentIds.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new Person(r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))));
    }

    private async Task<Dictionary<Guid, Guid?>> ManagersAsync(IReadOnlyCollection<Guid> employmentIds, DateOnly today, CancellationToken ct)
    {
        var rows = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => employmentIds.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => new { a.EmploymentId, a.ManagerEmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        return rows.GroupBy(r => r.EmploymentId).ToDictionary(g => g.Key, g => g.First().ManagerEmploymentId);
    }

    private async Task<(FormSchemaDocument? Schema, FormVersion? Version, FormDefinition? Form)> SchemaOfAsync(Guid versionId, CancellationToken ct)
    {
        var version = await db.Set<FormVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct).ConfigureAwait(false);
        if (version is null)
        {
            return (null, null, null);
        }

        var form = await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == version.FormId, ct).ConfigureAwait(false);
        return (FormRules.ParseSchema(version.Schema.RootElement).Schema, version, form);
    }

    /// <summary>The valid answers of an anonymous or named group: submitted assignments whose reviewer still exists and whose response row is submitted or locked.</summary>
    private async Task<List<(ReviewAssignment Assignment, FormResponse Response)>> AnswersAsync(Guid participantId, string reviewType, CancellationToken ct) =>
        (await (from a in db.Set<ReviewAssignment>().AsNoTracking()
                join r in db.Set<FormResponse>().AsNoTracking() on a.FormResponseId equals r.Id
                join e in db.Set<Employment>().AsNoTracking() on a.ReviewerEmploymentId equals e.Id
                where a.ParticipantId == participantId && a.ReviewType == reviewType && a.Status == "submitted" && (r.Status == "submitted" || r.Status == "locked")
                select new { a, r }).ToListAsync(ct).ConfigureAwait(false)).Select(x => (x.a, x.r)).ToList();

    private static object CycleHead(ReviewCycle c) => new { id = c.Id, name = c.Name, status = c.Status, cycleType = c.CycleType, periodStart = c.PeriodStart, periodEnd = c.PeriodEnd, reviewTypes = c.ReviewTypes };
}
