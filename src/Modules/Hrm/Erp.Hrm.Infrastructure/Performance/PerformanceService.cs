using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Performance;

/// <summary>
/// Performance (slice S1.49a Build items 1 to 3; FR-HRM-PRF-01, PRF-02, GHR-09, FR-XM-32). HR makes a review cycle (type, period, form, eligibility rule, phases with
/// deadlines), generates its participants from the rule, adds or leaves out people with a reason, opens it, moves it through its phases and closes it; a closed cycle takes
/// no change (database rule). Employees and managers set goals (KPI, OKR or scorecard) with weights and targets, cascade them from a parent goal (the children's weights
/// add up to the parent's at commit), submit them to the line manager through the approval route <c>hrm.goal</c>, and record progress (computed in decimal, append-only
/// history). An approved goal is changed only as a new version that needs approval again. Nobody approves their own request (the kernel's route refuses the requester).
/// </summary>
internal sealed partial class PerformanceService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IWorkflowService workflow,
    IRecordFiles files,
    IOrgStructure org) : IPerformanceService
{
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    /// <summary>One transaction under a lock on the cycle (generation, cascades and changes of one cycle never interleave); constraint refusals become answers.</summary>
    private async Task<PeopleResult> InTransactionAsync(Guid? lockOn, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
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
                    // Deferred constraints (the weights of a cascade) are checked here, before the commit, so a refusal is an answer and never a half-written set.
                    await db.Database.ExecuteSqlRawAsync("set constraints all immediate", ct).ConfigureAwait(false);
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

    /// <summary>The database's own refusals of this slice named in the people's terms; anything else as the other services answer it.</summary>
    private static PeopleResult Refused(PostgresException pg) => pg.ConstraintName switch
    {
        "ck_goals_weight_sum" => PeopleResult.Conflict(PerformanceRules.WeightsMismatch),
        "ck_goals_parent_cycle" => PeopleResult.Conflict(PerformanceRules.ParentNotUsable),
        "ck_review_cycle_closed" => PeopleResult.Conflict(PerformanceRules.CycleClosed),
        "ck_goal_updates_append_only" => PeopleResult.Conflict(GoalUpdateAppendOnly),
        _ => PersonService.Refusal(pg),
    };

    internal const string GoalUpdateAppendOnly = "errors.hrm.performance.update_append_only";

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private sealed record Person(string No, string Name);

    private async Task<Dictionary<Guid, Person>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Domain.Generated.Person>().AsNoTracking() on e.PersonId equals p.Id
                          where employmentIds.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new Person(r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))));
    }

    /// <summary>The unit and line manager of an employment on the company's date.</summary>
    private async Task<Dictionary<Guid, (Guid? UnitId, Guid? ManagerId)>> AssignmentsAsync(IReadOnlyCollection<Guid> employmentIds, DateOnly today, CancellationToken ct)
    {
        var rows = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => employmentIds.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => new { a.EmploymentId, a.OrgUnitId, a.ManagerEmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        return rows.GroupBy(r => r.EmploymentId).ToDictionary(g => g.Key, g => ((Guid?)g.First().OrgUnitId, g.First().ManagerEmploymentId));
    }

    private static Dictionary<string, string[]> Single(string field, string error) => new(StringComparer.Ordinal) { [field] = [error] };
}

/// <summary>The lock key of one review cycle (generation, cascades and approvals of its goals take the same lock).</summary>
internal static class PerformanceLock
{
    public static string Key(Guid cycleId) => "hrm.review_cycle:" + cycleId.ToString("D");
}
