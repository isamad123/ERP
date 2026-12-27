using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>The people whose names a team page shows: those whose record the caller may read (S1.84c, R-2600); without the right nobody.</summary>
internal static class TeamPeople
{
    private const string Read = "hrm.persons.read";

    public static async Task<IQueryable<Person>> NamedAsync(HrmDbContext db, IDataScopeFilter scope, IPermissionChecker permissions, CancellationToken ct) =>
        await permissions.HasPermissionAsync(Read, ct).ConfigureAwait(false)
            ? await scope.ApplyAsync(db.Set<Person>().AsNoTracking(), PersonAccess.Scope, "read", new DbContextScopeSource(db), ct).ConfigureAwait(false)
            : db.Set<Person>().AsNoTracking().Where(p => false);
}
