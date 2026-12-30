using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.People;

/// <summary>The people behind the rows of a list, in one look-up per page (part G29, R-3939): see <see cref="IRecordPeople"/>.</summary>
internal sealed class RecordPeopleService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog) : IRecordPeople
{
    public const string TooMany = "errors.data.invalid_request";

    private sealed record Owner(Guid Id, Guid EmploymentId, Guid? LoanTypeId = null);

    private DbContextScopeSource Source => new(db);

    public Task<PeopleResult> OfClaimsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        AnswerAsync(ids, ExpensePermissions.Read, async () => await (await scope.ApplyAsync(db.Set<ExpenseClaim>().AsNoTracking().Where(r => ids.Contains(r.Id)), ExpenseClaimAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .Select(r => new Owner(r.Id, r.EmploymentId, null)).ToListAsync(cancellationToken).ConfigureAwait(false), cancellationToken);

    public Task<PeopleResult> OfTripsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        AnswerAsync(ids, TravelPermissions.Read, async () => await (await scope.ApplyAsync(db.Set<TravelRequest>().AsNoTracking().Where(r => ids.Contains(r.Id)), TravelRequestAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .Select(r => new Owner(r.Id, r.EmploymentId, null)).ToListAsync(cancellationToken).ConfigureAwait(false), cancellationToken);

    public Task<PeopleResult> OfLoansAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        AnswerAsync(ids, LoanPermissions.LoansRead, async () => await (await scope.ApplyAsync(db.Set<Loan>().AsNoTracking().Where(r => ids.Contains(r.Id)), LoanAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .Select(r => new Owner(r.Id, r.EmploymentId, r.LoanTypeId)).ToListAsync(cancellationToken).ConfigureAwait(false), cancellationToken);

    private async Task<PeopleResult> AnswerAsync(IReadOnlyCollection<Guid> ids, string permission, Func<Task<List<Owner>>> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (ids.Count is 0 or > IRecordPeople.Most)
        {
            return PeopleResult.Invalid(TooMany);
        }

        var owners = await read().ConfigureAwait(false);
        var employmentIds = owners.Select(o => o.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var persons = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);
        var maps = await (await fields.PlanAsync(PersonAccess.Fields, PersonAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(persons, Source, ct).ConfigureAwait(false);
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var names = persons.Select((p, i) => (p.Id, Name: PersonNames.Display(p, maps[i], shown))).ToDictionary(x => x.Id, x => x.Name);
        if (shown.Count > 0)
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, [.. shown], "view", names.Values.Count(n => n is not null), ct).ConfigureAwait(false);
        }

        var typeIds = owners.Select(o => o.LoanTypeId).OfType<Guid>().Distinct().ToList();
        var types = typeIds.Count == 0 ? [] : (await db.Set<LoanType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToListAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.Id, t => new { code = t.Code, name = PolicyAttributeReader.Names(t.NameI18n) });
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = owners.Select(o => new
            {
                id = o.Id, employeeNo = employments.GetValueOrDefault(o.EmploymentId)?.EmployeeNo, name = employments.GetValueOrDefault(o.EmploymentId) is { } e ? names.GetValueOrDefault(e.PersonId) : null,
                loanType = o.LoanTypeId is { } type ? types.GetValueOrDefault(type) : null,
            }).ToList(),
        });
    }
}
