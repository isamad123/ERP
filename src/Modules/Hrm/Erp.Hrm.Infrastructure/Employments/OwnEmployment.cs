using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Whose record it is (CR-230, R-3230, R-3239): an employment is the user's own when it carries their sign-in, or when it belongs to the same person as one that does (an earlier or a second
/// employment keeps no sign-in of its own). Whoever enters leave, punches, roster days or a fact of an employment (X3, R-3348) by hand asks this first: somebody else does it for them. What jobs and approvals write is not asked.
/// </summary>
internal static class OwnEmployment
{
    /// <summary>What whoever enters a fact of their own employment is told where no second person approves it (X3, R-3348).</summary>
    public const string Refused = "errors.hrm.employment.own_entry";

    /// <summary>One's own change waits for a second person, and the company has nobody else who may decide it (R-3903).</summary>
    public const string NobodyElse = "errors.hrm.employment.own_nobody_else";

    public static async Task<bool> IsAsync(HrmDbContext db, Employment employment, Guid user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        return employment.UserRef == user
            || await db.Set<Employment>().AsNoTracking().AnyAsync(x => x.PersonId == employment.PersonId && x.UserRef == user, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The users of the person the employment belongs to, its own first: the people an approval about it concerns (FR-XM-32) and whom a notice reaches.
    /// </summary>
    public static async Task<List<Guid>> UsersAsync(HrmDbContext db, Employment employment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var others = await db.Set<Employment>().AsNoTracking().Where(x => x.PersonId == employment.PersonId && x.UserRef != null).OrderByDescending(x => x.JoiningDate).ThenBy(x => x.Id)
            .Select(x => x.UserRef!.Value).ToListAsync(ct).ConfigureAwait(false);
        return [.. (employment.UserRef is { } own ? others.Prepend(own) : others).Distinct()];
    }

    /// <summary>Every employment of the person who is signed in; empty for a user without one.</summary>
    public static async Task<HashSet<Guid>> IdsAsync(HrmDbContext db, Guid user, CancellationToken ct)
    {
        var mine = db.Set<Employment>().AsNoTracking();
        return [.. await mine.Where(x => mine.Any(y => y.PersonId == x.PersonId && y.UserRef == user)).Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false)];
    }
}
