using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// Whose papers the files of a request are (X3, CR-263, R-3354; FR-KRN-DOC-01, GHR-02): the person the request is about keeps them, through any employment of theirs. Whoever made the request for somebody
/// else has them only while it waits, and only while they could still make such a request for that person: a former manager or a role taken away ends it. An owner whose requests one person makes for another
/// asks here, and is an <see cref="Erp.Kernel.Contracts.Documents.IOwnFileChangesOwner"/>, so nobody removes or replaces a paper somebody else added.
/// </summary>
internal static class RequestFiles
{
    public static Task<bool> IsPersonAsync(HrmDbContext db, Guid user, Guid employmentId, CancellationToken ct) => OwnRows.OfPerson(db, user).AnyAsync(e => e.Id == employmentId, ct);

    /// <summary>Whether the caller made the request for somebody else and still has it: <paramref name="mayMake"/> is the right to make one for this very person, as it stands now.</summary>
    public static bool IsMaker(Guid user, Guid createdBy, bool waits, bool mayMake) => createdBy == user && waits && mayMake;
}
