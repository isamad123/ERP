using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Learning.Training;

/// <summary>
/// Mandatory training, certifications and learning reports (slice S1.50b Build items 5, 6 and 8; FR-HRM-LND-04, LND-05, GHR-09, FR-XM-32). A rule is saved
/// with the S1.23 rule language and makes its items at once (the daily job makes them for new joiners); HR waives an item with a reason, never its own
/// (FR-XM-32). Certifications are the latest uncorrected learning record of each person and course that carries an expiry date. Every read is inside the data
/// scope of the caller's grant; the reports count the same rows the lists show.
/// </summary>
internal sealed partial class TrainingService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    ISettings settings,
    IOrgStructure org) : ITrainingService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private const int MostRows = 500;

    private sealed record PersonLine(string No, string Name);

    private DbContextScopeSource Source => new(db);

    private static Dictionary<string, string> Names(JsonDocument names) =>
        names.RootElement.ValueKind == JsonValueKind.Object
            ? names.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];

    private async Task<PeopleResult> InTransactionAsync(Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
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

    private async Task<bool> MayManageRulesAsync(Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(LearningPermissions.ManageRules, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(new MandatoryTrainingRule { CompanyId = companyId }, MandatoryTrainingRuleAccess.Scope, "manage", Source, ct).ConfigureAwait(false);

    private async Task<Dictionary<Guid, PersonLine>> PeopleAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          where employmentIds.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).ToListAsync(ct).ConfigureAwait(false);
        return rows.ToDictionary(r => r.Id, r => new PersonLine(r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.LastName }.Where(x => !string.IsNullOrWhiteSpace(x)))));
    }

    /// <summary>The unit each person belongs to on the company's date (several companies: each by its own date).</summary>
    private async Task<Dictionary<Guid, Guid?>> UnitsAsync(IReadOnlyCollection<(Guid Employment, Guid Company)> people, CancellationToken ct)
    {
        var units = new Dictionary<Guid, Guid?>();
        var now = clock.UtcNow;
        foreach (var group in people.GroupBy(p => p.Company))
        {
            var today = await applier.TodayAsync(group.Key, now, ct).ConfigureAwait(false);
            var ids = group.Select(g => g.Employment).Distinct().ToList();
            var rows = await db.Set<EmploymentAssignment>().AsNoTracking()
                .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
                .Select(a => new { a.EmploymentId, a.OrgUnitId }).ToListAsync(ct).ConfigureAwait(false);
            foreach (var r in rows)
            {
                units[r.EmploymentId] = r.OrgUnitId;
            }
        }

        return units;
    }

    private async Task<Dictionary<Guid, string>> UnitNamesAsync(IEnumerable<Guid?> unitIds, CancellationToken ct)
    {
        var ids = unitIds.Where(u => u is not null).Select(u => u!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var found = await org.FindAsync(OrgRecordKind.OrgUnit, ids, ct).ConfigureAwait(false);
        return found.ToDictionary(o => o.Id, o => o.Name.TryGetValue("en", out var en) ? en : o.Name.Values.FirstOrDefault() ?? o.Code);
    }

    /// <summary>
    /// The employments a "my" list is about: the caller's own current ones, or the one named when the data scope of the grant allows it (<paramref name="inScope"/>). Null when a
    /// named employment does not exist or is out of scope (the answer is then "not found").
    /// </summary>
    private async Task<List<Employment>?> OwnAsync(Guid? employmentId, Func<Employment, ValueTask<bool>> inScope, CancellationToken ct)
    {
        if (employmentId is { } id && id != Guid.Empty)
        {
            var named = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
            return named is not null && (named.UserRef == actor.UserId || await inScope(named).ConfigureAwait(false)) ? [named] : null;
        }

        return await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).ToListAsync(ct).ConfigureAwait(false);
    }
}
