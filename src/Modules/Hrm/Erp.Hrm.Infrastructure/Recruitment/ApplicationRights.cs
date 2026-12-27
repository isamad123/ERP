using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>A right of recruitment asked for the application it is used on (S1.84c, R-2600): the right of a role for another company or unit does not count.</summary>
internal static class ApplicationRights
{
    /// <summary>The caller works on the application and holds the right for it.</summary>
    public static async Task<bool> WorksOnAsync(this IDataScopeFilter scope, JobApplication application, string permission, DbContextScopeSource source, CancellationToken ct) =>
        await scope.AllowsAsync(application, ApplicationAccess.Scope, "manage", source, ct).ConfigureAwait(false)
        && await scope.HoldsForAsync(application, permission, source, ct).ConfigureAwait(false);

    /// <summary>The right alone, for the application: whoever asks has decided already that the caller may see it.</summary>
    public static async Task<bool> HoldsForAsync(this IDataScopeFilter scope, JobApplication application, string permission, DbContextScopeSource source, CancellationToken ct) =>
        await scope.AllowsAsync(application, ApplicationAccess.Scope.AskedBy(permission), ActionOf(permission), source, ct).ConfigureAwait(false);

    /// <summary>The applications the right covers, whether or not the caller reads applications.</summary>
    public static async Task<IQueryable<JobApplication>> HeldForAsync(this IDataScopeFilter scope, IQueryable<JobApplication> all, string permission, DbContextScopeSource source, CancellationToken ct) =>
        await scope.ApplyAsync(all, ApplicationAccess.Scope.AskedBy(permission), ActionOf(permission), source, ct).ConfigureAwait(false);

    private static string ActionOf(string permission) => permission[(permission.LastIndexOf('.') + 1)..];

    /// <summary>The ids of the applications the right covers.</summary>
    public static async Task<HashSet<Guid>> CoveredAsync(this IDataScopeFilter scope, IQueryable<JobApplication> all, IEnumerable<Guid> applicationIds, string permission, DbContextScopeSource source, CancellationToken ct)
    {
        var ids = applicationIds.Distinct().ToList();
        var covered = await scope.ApplyActionAsync(all.Where(a => ids.Contains(a.Id)), ApplicationAccess.Scope, permission, source, ct).ConfigureAwait(false);
        return [.. await covered.Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false)];
    }
}
