using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// Whose leave it is (CR-230, R-3230): an employment is the user's own when it carries their sign-in, or when it belongs to the same person as one that does (an earlier or a second
/// employment keeps no sign-in of its own). Whoever makes a manual entry of leave asks this first; what the jobs, the approvals and the year end post is not asked.
/// </summary>
internal static class LeaveOwn
{
    public static async Task<bool> IsAsync(HrmDbContext db, Employment employment, Guid user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        return employment.UserRef == user
            || await db.Set<Employment>().AsNoTracking().AnyAsync(x => x.PersonId == employment.PersonId && x.UserRef == user, ct).ConfigureAwait(false);
    }
}
