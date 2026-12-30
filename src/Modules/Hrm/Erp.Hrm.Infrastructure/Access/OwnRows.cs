using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Access;

/// <summary>
/// Whose a row is, for the tables whose generated reads leave out the rows about the caller (design key <c>not_own</c>, S1.100, R-3161). A person is recognised through every employment of theirs,
/// an earlier one and one in another company included, not only the one the row names.
/// </summary>
internal static class OwnRows
{
    /// <summary>What HR did to an installment and why is not for the borrower.</summary>
    public static IQueryable<LoanAdjustment> LeaveOut(IQueryable<LoanAdjustment> rows, DbContext db, ICurrentActor actor)
    {
        var own = OfPerson(db, actor.UserId);
        return rows.Where(a => !db.Set<Loan>().Any(l => l.Id == a.LoanId && own.Any(e => e.Id == l.EmploymentId)));
    }

    /// <summary>What a manager and HR propose about a probation is not for the person (R-1754).</summary>
    public static IQueryable<ProbationRecord> LeaveOut(IQueryable<ProbationRecord> rows, DbContext db, ICurrentActor actor)
    {
        var own = OfPerson(db, actor.UserId);
        return rows.Where(p => !own.Any(e => e.Id == p.EmploymentId));
    }

    /// <summary>Every user of a person: the subjects of a request about any employment of theirs (FR-XM-32).</summary>
    public static async Task<List<Guid>> UsersOfAsync(DbContext db, Guid person, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.PersonId == person && e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().Order().ToListAsync(ct).ConfigureAwait(false);

    /// <summary>Every sign-in of the person behind a user, the user itself included.</summary>
    public static async Task<HashSet<Guid>> SignInsOfAsync(DbContext db, Guid user, CancellationToken ct) =>
        [user, .. await OfPerson(db, user).Where(e => e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false)];

    /// <summary>Every employment of the person behind a user.</summary>
    public static IQueryable<Employment> OfPerson(DbContext db, Guid user) =>
        db.Set<Employment>().AsNoTracking().Where(e => db.Set<Employment>().Any(mine => mine.UserRef == user && mine.PersonId == e.PersonId));
}
