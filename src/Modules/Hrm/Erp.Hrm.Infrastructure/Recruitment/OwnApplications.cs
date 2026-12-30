using Erp.Hrm.Application.People;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The applications of whoever is signed in (X4, R-3959; FR-XM-32): the person is known by every employment of theirs and by candidate records that were merged with theirs. Who has an application for a
/// posting does nothing as staff on the applications of that posting, their own and the others': another recruiter or HR does it. The board stays readable, without scores.
/// </summary>
internal static class OwnApplications
{
    /// <summary>The refusal for the posting, or null for somebody who did not apply for it.</summary>
    public static async Task<PeopleResult?> RefusalAsync(HrmDbContext db, Guid postingId, Guid user, CancellationToken ct) =>
        await OnPostingAsync(db, postingId, user, ct).ConfigureAwait(false) ? PeopleResult.Forbidden(RecruitmentErrors.OwnPosting) : null;

    /// <summary>Whether the person has an application for the posting, whatever became of it.</summary>
    public static async Task<bool> OnPostingAsync(HrmDbContext db, Guid postingId, Guid user, CancellationToken ct)
    {
        var mine = await CandidatesAsync(db, user, ct).ConfigureAwait(false);
        return mine.Count > 0 && await db.Set<Domain.Generated.Application>().AsNoTracking().AnyAsync(a => a.PostingId == postingId && mine.Contains(a.CandidateId), ct).ConfigureAwait(false);
    }

    /// <summary>The candidate records of the person: those an employment of theirs applied with, and every one merged with them in either direction.</summary>
    public static async Task<List<Guid>> CandidatesAsync(HrmDbContext db, Guid user, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""
            with recursive mine as (
                select c.id, c.merged_into_id from hrm.candidates c join hrm.employments e on e.id = c.employment_id
                where e.person_id in (select m.person_id from hrm.employments m where m.user_ref = {user})
                union select c.id, c.merged_into_id from hrm.candidates c join mine on c.merged_into_id = mine.id or c.id = mine.merged_into_id)
            select id as "Value" from mine
            """).ToListAsync(ct).ConfigureAwait(false);
}
