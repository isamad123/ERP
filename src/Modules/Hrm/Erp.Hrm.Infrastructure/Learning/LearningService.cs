using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Learning;

/// <summary>
/// Learning (slice S1.50a Build items 1 to 4; FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32). A session is scheduled by HR or a trainer, opened for enrolment and
/// cancelled or completed by them. A person is enrolled by asking for a seat (their own, or a nominated person's inside the data scope of the grant): the
/// request is checked for prerequisites and the unit's training budget and then decided by the approval route (<c>hrm.enrolment</c>: line manager, plus HR
/// when the cost goes over budget); the seat or the waitlist place is given when it is approved, under a lock on the session so the capacity is never
/// exceeded. A seat that comes free goes to the earliest on the waitlist. Results of a session are recorded once, and write the learning record, which is
/// append-only: a mistake is a correction row (database rule). Nobody decides their own enrolment (the kernel's route refuses the requester and the subject).
/// </summary>
internal sealed partial class LearningService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    IWorkflowService workflow,
    ISettings settings,
    IRecordFiles files) : ILearningService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private static readonly string[] LiveEnrolment = ["nominated", "enrolled", "waitlisted", "attended", "completed", "failed", "no_show"];

    private DbContextScopeSource Source => new(db);

    /// <summary>One transaction under the session's lock (two requests, withdrawals or decisions on one session never interleave); lock and deadlock refusals become a conflict.</summary>
    private async Task<PeopleResult> InTransactionAsync(Guid sessionId, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({LearningLock.Key(sessionId)}, 0))", ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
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
            return PersonService.Refusal(pg);
        }
    }

    private static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static Dictionary<string, string> Names(JsonDocument names) =>
        names.RootElement.ValueKind == JsonValueKind.Object
            ? names.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];

    private static string? EnglishName(JsonDocument names) =>
        Names(names) is var n && n.TryGetValue("en", out var en) ? en : n.Values.FirstOrDefault();

    /// <summary>The person the request is for: the employment named, else the caller's own (exactly one current employment), inside the data scope of the grant.</summary>
    private async Task<(Employment? Employment, PeopleResult? Failure)> EmploymentAsync(Guid? employmentId, string action, CancellationToken ct)
    {
        Employment? employment;
        if (employmentId is { } id && id != Guid.Empty)
        {
            employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
        }
        else
        {
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
            if (own.Count != 1)
            {
                return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [LearningRules.Required] }));
            }

            employment = own[0];
        }

        if (employment is null || !await scope.AllowsAsync(new SessionEnrollment { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, SessionEnrollmentAccess.Scope, action, Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return CurrentStatuses.Contains(employment.Status) ? (employment, null) : (null, PeopleResult.Conflict(LearningRules.EmploymentClosed));
    }

    private async Task<bool> MayManageAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(LearningPermissions.Manage, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new CourseSession { CompanyId = companyId }, CourseSessionAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    /// <summary>The number of people holding a seat of the session now.</summary>
    private async Task<int> SeatsTakenAsync(Guid sessionId, CancellationToken ct) =>
        await db.Set<SessionEnrollment>().CountAsync(e => e.SessionId == sessionId && (e.Status == "enrolled" || e.Status == "attended" || e.Status == "completed" || e.Status == "failed" || e.Status == "no_show"), ct).ConfigureAwait(false);

    /// <summary>The training budget of a company per unit and year (Q3); 0 means no check.</summary>
    private async Task<decimal> BudgetAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(Contracts.Generated.HrmSettingKeys.HrmLndBudgetPerUnit, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) ? d : 0m;
    }

    private async Task<(Guid? UnitId, Guid? ManagerEmploymentId)> AssignmentOfAsync(Guid employmentId, DateOnly today, CancellationToken ct)
    {
        var a = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(x => x.EmploymentId == employmentId && x.ValidFrom <= today && (x.ValidTo == null || x.ValidTo > today))
            .Select(x => new { x.OrgUnitId, x.ManagerEmploymentId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return a is null ? (null, null) : (a.OrgUnitId, a.ManagerEmploymentId);
    }

    private void Raise(string type, CourseSession session, Course course, Employment employee, DateTimeOffset now, string? reason = null) =>
        LearningSeats.Raise(applier, actor.UserId, type, session, course, employee, now, reason);
}

/// <summary>The lock key of one session (the enrolment handler of the approval route takes the same lock).</summary>
internal static class LearningLock
{
    public static string Key(Guid sessionId) => "hrm.course_session:" + sessionId.ToString("D");
}
