using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// Who may see a payslip (FR-HRM-DOC-08, GHR-06, FR-HRM-SSP-01): an employee sees only the payslips of their own employments (the signed-in user's, whatever the status of the employment: a
/// former employee keeps their access), and everybody else needs <c>hrm.pay.payslip.read_all</c>, the data scope of the result and the salary field class of its amounts. Anything else is
/// "not found", never "forbidden", so the existence of a payslip is not told.
/// </summary>
internal sealed class PayslipAccess(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields)
{
    private DbContextScopeSource Source => new(db);

    /// <summary>Whether the employment is the signed-in user's own.</summary>
    public async Task<bool> IsOwnAsync(Guid employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        return user != Guid.Empty && await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == user, ct).ConfigureAwait(false);
    }

    /// <summary>The employments of the signed-in user (all statuses).</summary>
    public async Task<IReadOnlyList<Guid>> OwnEmploymentsAsync(CancellationToken ct)
    {
        var user = actor.UserId;
        return user == Guid.Empty || !await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, ct).ConfigureAwait(false) ? [] : await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Own payslip, or read_all with the result in the caller's scope and its net visible under field security.</summary>
    public async Task<bool> CanSeeAsync(PayResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (await IsOwnAsync(result.EmploymentId, ct).ConfigureAwait(false) && await permissions.HasPermissionAsync(PayslipPermissions.OwnRead, ct).ConfigureAwait(false))
        {
            return true;
        }

        return await CanSeeAllAsync(result, ct).ConfigureAwait(false);
    }

    /// <summary>The read_all route alone (a person looking at the payslips of others).</summary>
    public async Task<bool> CanSeeAllAsync(PayResult result, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReadAll, ct).ConfigureAwait(false)
            || !await scope.AllowsActionAsync(result, PayResultAccess.Scope, PayslipPermissions.ReadAll, Source, ct).ConfigureAwait(false))
        {
            return false;
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync([result], Source, ct).ConfigureAwait(false);
        return access.Count > 0 && access[0].Of("net") >= FieldAccessLevel.ReadOnly;
    }
}
