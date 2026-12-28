using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// Who may see and change a letter (slice S1.24b; FR-HRM-DOC-05, DOC-08, GHR-02): the read permission and data scope of the grant on the table; a salary letter only for a holder of
/// the salary right whose field rules show this person's salary (or the employee it is about; G9, R-3302); an HR user (who may draft or issue) sees every status, anyone else only the issued and acknowledged letters of their own.
/// Used by the letter service, the template data provider and the owner of the letters' files, so every route to a letter follows the same answer.
/// </summary>
internal sealed class LetterAccess(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields)
{
    internal DbContextScopeSource Source => new(db);

    public async Task<bool> IsHrAsync(CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(LetterPermissions.Create, cancellationToken).ConfigureAwait(false)
        || await permissions.HasPermissionAsync(LetterPermissions.Issue, cancellationToken).ConfigureAwait(false);

    public async Task<bool> HasSalaryRightAsync(CancellationToken cancellationToken) => await permissions.HasPermissionAsync(LetterPermissions.Salary, cancellationToken).ConfigureAwait(false);

    /// <summary>True when the caller holds the permission of the action and the data scope covers the letter (not yet the salary and status rules).</summary>
    public async Task<bool> InScopeAsync(EmployeeLetter row, string action, CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(action switch
        {
            "read" => LetterPermissions.Read,
            "create" => LetterPermissions.Create,
            _ => LetterPermissions.Update,
        }, cancellationToken).ConfigureAwait(false)
        && await scope.AllowsAsync(row, EmployeeLetterAccess.Scope, action, Source, cancellationToken).ConfigureAwait(false);

    /// <summary>The letters (already in scope) the caller may see by the salary rule and the status rule.</summary>
    public async Task<List<EmployeeLetter>> VisibleAsync(IReadOnlyList<EmployeeLetter> rows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return [];
        }

        // Each right counts for the letters of its own company and people (S1.84c, R-2600).
        var hr = await CoveredAsync(rows, LetterPermissions.Create, cancellationToken).ConfigureAwait(false);
        hr.UnionWith(await CoveredAsync(rows, LetterPermissions.Issue, cancellationToken).ConfigureAwait(false));
        var salary = await CoveredAsync(rows, LetterPermissions.Salary, cancellationToken).ConfigureAwait(false);
        if (salary.Count > 0 && rows.Any(r => r.ContainsSalary))
        {
            var shown = await SalaryShownAsync(cancellationToken).ConfigureAwait(false);
            salary.ExceptWith(rows.Where(r => salary.Contains(r.Id) && !shown(r.CompanyId, r.EmploymentId)).Select(r => r.Id).ToList());
        }

        var own = await OwnEmploymentsAsync(rows, cancellationToken).ConfigureAwait(false);
        return [.. rows.Where(r =>
        {
            var mine = own.Contains(r.EmploymentId);
            if (r.ContainsSalary && !salary.Contains(r.Id) && !mine)
            {
                return false; // FR-HRM-DOC-08: not listed and not opened
            }

            return hr.Contains(r.Id) || (mine && r.Status is LetterStatuses.Issued or LetterStatuses.Acknowledged);
        })];
    }

    /// <summary>
    /// Whether the field rules of the caller's roles show the salary of a person (R-3302): the total and the amounts of the parts, through a role whose reach covers this very person. A masked value is not shown.
    /// Judged in memory by the locating columns, so a list of letters asks once.
    /// </summary>
    private async Task<Func<Guid, Guid, bool>> SalaryShownAsync(CancellationToken ct)
    {
        var totals = await fields.PlanAsync(CompensationAssignmentAccess.Fields, CompensationAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var parts = await fields.PlanAsync(CompensationLineAccess.Fields, CompensationLineAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        return (company, employment) => totals.OfCovered(new CompensationAssignment { CompanyId = company, EmploymentId = employment, CurrencyCode = string.Empty }).Shows("gross_amount")
            && parts.OfCovered(new CompensationLine { CompanyId = company }).Shows("amount");
    }

    /// <summary>Whether the caller may see this person's salary: the right, its reach and the field rules.</summary>
    public async Task<bool> HasSalaryRightAsync(Employment employment, CancellationToken cancellationToken) =>
        await HasSalaryRightAsync(cancellationToken).ConfigureAwait(false)
        && await scope.AllowsAsync(employment, EmploymentAccess.Scope.AskedBy(LetterPermissions.Salary), "read", Source, cancellationToken).ConfigureAwait(false)
        && (await SalaryShownAsync(cancellationToken).ConfigureAwait(false))(employment.CompanyId, employment.Id);

    /// <summary>Whether the caller drafts or issues letters of this person.</summary>
    public async Task<bool> IsHrOfAsync(EmployeeLetter row, CancellationToken cancellationToken) =>
        (await CoveredAsync([row], LetterPermissions.Create, cancellationToken).ConfigureAwait(false)).Count == 1
        || (await CoveredAsync([row], LetterPermissions.Issue, cancellationToken).ConfigureAwait(false)).Count == 1;

    /// <summary>The ids of the letters a right covers: a right of a role for another company or other people does not count.</summary>
    private async Task<HashSet<Guid>> CoveredAsync(IReadOnlyList<EmployeeLetter> rows, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return [];
        }

        if (rows.Count == 1) // also a letter not saved yet
        {
            return await scope.AllowsActionAsync(rows[0], EmployeeLetterAccess.Scope, permission, Source, ct).ConfigureAwait(false) ? [rows[0].Id] : [];
        }

        var ids = rows.Select(r => r.Id).ToList();
        var covered = await scope.ApplyActionAsync(db.Set<EmployeeLetter>().AsNoTracking().Where(l => ids.Contains(l.Id)), EmployeeLetterAccess.Scope, permission, Source, ct).ConfigureAwait(false);
        return [.. await covered.Select(l => l.Id).ToListAsync(ct).ConfigureAwait(false)];
    }

    public async Task<bool> VisibleAsync(EmployeeLetter row, CancellationToken cancellationToken) =>
        (await VisibleAsync([row], cancellationToken).ConfigureAwait(false)).Count == 1;

    /// <summary>The employments among the letters that belong to the caller.</summary>
    public async Task<HashSet<Guid>> OwnEmploymentsAsync(IReadOnlyList<EmployeeLetter> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var user = actor.UserId;
        return [.. await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserRef == user).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false)];
    }

    public async Task<bool> IsOwnAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var user = actor.UserId;
        return await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == user, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Set by the letter service for the one letter it is making and issuing on behalf of a self-service request (slice S1.24b, FR-HRM-DOC-07): the employee has no right
/// to a draft, but the service may render and store the letter it just made for them. Scoped to the request; never set from request input.
/// </summary>
internal sealed class LetterIssuing
{
    public Guid? Id { get; private set; }

    public bool Allows(Guid id) => Id == id;

    public IDisposable Begin(Guid id)
    {
        Id = id;
        return new Scope(this);
    }

    private sealed class Scope(LetterIssuing owner) : IDisposable
    {
        public void Dispose() => owner.Id = null;
    }
}
