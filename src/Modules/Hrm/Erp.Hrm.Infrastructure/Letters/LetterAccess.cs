using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// Who may see and change a letter (slice S1.24b; FR-HRM-DOC-05, DOC-08, GHR-02): the read permission and data scope of the grant on the table; a salary letter only for a holder of
/// the salary right whose field rules show this person's salary (or the employee it is about; G9, R-3302); a letter of a type that states no salary only for a role that shows HR's letters (<see cref="HrmFieldResources.HrLetters"/>, R-3526).
/// An HR user (who may draft or issue) sees every status, except of letters about themselves: of those everybody sees only the issued and acknowledged ones (R-3524, judged by the person, so a second employment counts).
/// Used by the letter service, the template data provider and the owner of the letters' files, so every route to a letter follows the same answer.
/// </summary>
internal sealed class LetterAccess(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, LetterTypes types)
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
        var hr = await MadeByAsync(rows, cancellationToken).ConfigureAwait(false);
        var salary = await CoveredAsync(rows, LetterPermissions.Salary, cancellationToken).ConfigureAwait(false);
        if (salary.Count > 0 && rows.Any(r => r.ContainsSalary))
        {
            var shown = await SalaryShownAsync(cancellationToken).ConfigureAwait(false);
            salary.ExceptWith(rows.Where(r => salary.Contains(r.Id) && !shown(r.CompanyId, r.EmploymentId)).Select(r => r.Id).ToList());
        }

        // FR-HRM-DOC-08: a salary letter is not listed and not opened without the salary; one about oneself is shown once it is given.
        var own = await AboutSelfAsync([.. rows.Select(r => r.EmploymentId)], cancellationToken).ConfigureAwait(false);
        return [.. rows.Where(r => own.Contains(r.EmploymentId) ? r.Status is LetterStatuses.Issued or LetterStatuses.Acknowledged : hr.Contains(r.Id) && (!r.ContainsSalary || salary.Contains(r.Id)))];
    }

    /// <summary>
    /// The drafts among the letters that the caller may only cancel (R-3521): they state a salary the caller may not see. Who drafts HR's letters and may cancel them learns that the draft is there, never what it says, so that one
    /// that is no longer true does not stay behind.
    /// </summary>
    public async Task<HashSet<Guid>> OnlyCancelledAsync(IReadOnlyList<EmployeeLetter> rows, IReadOnlyCollection<EmployeeLetter> visible, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var seen = visible.Select(r => r.Id).ToHashSet();
        var closed = rows.Where(r => r is { ContainsSalary: true, Status: LetterStatuses.Draft } && !seen.Contains(r.Id)).ToList();
        if (closed.Count == 0)
        {
            return [];
        }

        var may = await CoveredAsync(closed, LetterPermissions.Cancel, cancellationToken).ConfigureAwait(false);
        may.IntersectWith(await CoveredAsync(closed, LetterPermissions.Create, cancellationToken).ConfigureAwait(false));
        var shown = await HrShownAsync(cancellationToken).ConfigureAwait(false);
        var own = await AboutSelfAsync([.. closed.Select(r => r.EmploymentId)], cancellationToken).ConfigureAwait(false);
        return [.. closed.Where(r => may.Contains(r.Id) && shown(r) && !own.Contains(r.EmploymentId)).Select(r => r.Id)];
    }

    /// <summary>The letters among the rows that the caller's roles draft or issue: each role for its own companies and people, and for HR's letters only when it shows them.</summary>
    private async Task<HashSet<Guid>> MadeByAsync(IReadOnlyList<EmployeeLetter> rows, CancellationToken ct)
    {
        var made = await CoveredAsync(rows, LetterPermissions.Create, ct).ConfigureAwait(false);
        made.UnionWith(await CoveredAsync(rows, LetterPermissions.Issue, ct).ConfigureAwait(false));
        var byCode = await types.ByCodeAsync(ct).ConfigureAwait(false);
        // A type says who handles it (R-3353): HR's alone stay HR's even when an earlier letter of the type stated a salary.
        var hrs = rows.Where(r => made.Contains(r.Id) && (byCode.TryGetValue(r.LetterType, out var type)
            ? type.HandledBy == LetterHandlers.Hr || (!r.ContainsSalary && type.Salary == LetterSalaryRules.None) : !r.ContainsSalary)).ToList();
        if (hrs.Count > 0)
        {
            var shown = await HrShownAsync(ct).ConfigureAwait(false);
            made.ExceptWith(hrs.Where(r => !shown(r)).Select(r => r.Id));
        }

        return made;
    }

    private async Task<Func<EmployeeLetter, bool>> HrShownAsync(CancellationToken ct)
    {
        var drafts = await fields.PlanAsync(HrmFieldResources.HrLetters, EmployeeLetterAccess.Scope, "create", Source, ct).ConfigureAwait(false);
        var issues = await fields.PlanAsync(HrmFieldResources.HrLetters, EmployeeLetterAccess.Scope, "issue", Source, ct).ConfigureAwait(false);
        return row => drafts.OfCovered(row).Shows(HrmFieldResources.HrLettersField) || issues.OfCovered(row).Shows(HrmFieldResources.HrLettersField);
    }

    /// <summary>Whether the caller drafts letters of the type for this person: one that states no salary is HR's, and so is one the type leaves to HR.</summary>
    public async Task<bool> MakesAsync(Employment employment, LetterTypeView type, CancellationToken cancellationToken) =>
        (type.Salary != LetterSalaryRules.None && type.HandledBy != LetterHandlers.Hr)
        || (await fields.PlanAsync(HrmFieldResources.HrLetters, EmployeeLetterAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
            .OfCovered(new EmployeeLetter { CompanyId = employment.CompanyId, EmploymentId = employment.Id }).Shows(HrmFieldResources.HrLettersField);

    /// <summary>Whether any of the caller's roles makes HR's letters somewhere (the choice of letter types; each letter is judged for its person).</summary>
    public async Task<bool> MakesHrLettersAsync(CancellationToken cancellationToken) =>
        (await fields.ForAsync(HrmFieldResources.HrLetters, "create", null, cancellationToken).ConfigureAwait(false)).Shows(HrmFieldResources.HrLettersField);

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

    /// <summary>Whether the caller drafts or issues this letter; never one about themselves.</summary>
    public async Task<bool> IsHrOfAsync(EmployeeLetter row, CancellationToken cancellationToken) =>
        (await MadeByAsync([row], cancellationToken).ConfigureAwait(false)).Count == 1 && !await IsAboutSelfAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false);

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

    /// <summary>The employments that are the caller's own person, whichever user they are linked to: nobody makes, words, sends, issues or approves a letter about themselves (R-3524).</summary>
    public async Task<HashSet<Guid>> AboutSelfAsync(IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken) =>
        [.. await OwnRows.OfPerson(db, actor.UserId).Where(e => employmentIds.Contains(e.Id)).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false)];

    public async Task<bool> IsAboutSelfAsync(Guid employmentId, CancellationToken cancellationToken) => (await AboutSelfAsync([employmentId], cancellationToken).ConfigureAwait(false)).Count == 1;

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
