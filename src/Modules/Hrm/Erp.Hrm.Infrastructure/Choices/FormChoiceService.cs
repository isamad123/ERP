using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Choices;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Choices;

/// <summary>Names for the forms that choose a linked record (gap part G2). Reads only; each method asks the right of the form for the company (R-2287).</summary>
internal sealed class FormChoiceService(HrmDbContext db, ICallerAccess caller, IPermissionChecker permissions) : IFormChoiceService
{
    public async Task<PeopleResult> LoanTypeAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(companyId, cancellationToken, LoanPermissions.TypesCreate, LoanPermissions.TypesUpdate).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var components = await ComponentsAsync(companyId, "deduction", cancellationToken).ConfigureAwait(false);
        var policies = await db.Set<Policy>().AsNoTracking().Where(p => p.CompanyId == companyId && !p.IsDeleted && p.PolicyType == LoanPolicy.PolicyType)
            .OrderBy(p => p.Code).Select(p => new { p.Id, p.Code, p.NameI18n }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { components, policies = policies.Select(p => new { id = p.Id, code = p.Code, name = p.NameI18n.RootElement }) });
    }

    public async Task<PeopleResult> ExpenseCategoryAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(companyId, cancellationToken, "hrm.expense_categories.create", "hrm.expense_categories.update").ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Every kind of pay part: the server takes any pay part of the company for a claim (ExpenseClaimService).
        return Done(new { components = await ComponentsAsync(companyId, null, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> PayGroupBankAccountsAsync(Guid companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(companyId, cancellationToken, "hrm.pay_groups.create", "hrm.pay_groups.update").ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return Done(new { accounts = await CompanyAccountChoices.ReadAsync(db, companyId, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> TaxRuleVersionsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(TaxPermissions.Preview, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await (from p in db.Set<Policy>().AsNoTracking()
                          join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                          where !p.IsDeleted && p.PolicyType == "tax_rule"
                          orderby p.Code, v.Version descending
                          select new { v.Id, p.CompanyId, p.Code, v.Version, v.Status, v.ValidFrom }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var covered = new Dictionary<Guid, bool>();
        var items = new List<object>();
        foreach (var r in rows)
        {
            if (!covered.TryGetValue(r.CompanyId, out var may))
            {
                covered[r.CompanyId] = may = await caller.CoversCompanyAsync(TaxPermissions.Preview, r.CompanyId, cancellationToken).ConfigureAwait(false);
            }

            if (may)
            {
                items.Add(new { versionId = r.Id, code = r.Code, version = r.Version, status = r.Status, validFrom = r.ValidFrom });
            }
        }

        return Done(new { items });
    }

    private async Task<List<object>> ComponentsAsync(Guid companyId, string? kind, CancellationToken ct) =>
        (await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == companyId && !c.IsDeleted && c.IsActive && (kind == null || c.Kind == kind))
            .OrderBy(c => c.Code).Select(c => new { c.Id, c.Code, c.NameI18n }).ToListAsync(ct).ConfigureAwait(false))
        .Select(c => (object)new { id = c.Id, code = c.Code, name = c.NameI18n.RootElement }).ToList();

    private async Task<bool> MayAsync(Guid companyId, CancellationToken ct, params string[] anyOf)
    {
        foreach (var permission in anyOf)
        {
            if (await caller.CoversCompanyAsync(permission, companyId, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static PeopleResult Done(object body) => new(PeopleOutcome.Done, Body: body);
}
