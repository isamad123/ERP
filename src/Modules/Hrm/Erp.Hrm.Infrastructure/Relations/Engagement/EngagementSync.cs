using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

/// <summary>Publishing an announcement and keeping its audience in step: shared by the endpoint and the hourly job (slice S1.72c instalment 2).</summary>
internal static class EngagementSync
{
    /// <summary>Publishes a draft: works out who it reaches, writes the audience rows and tells them (link only). The caller saves.</summary>
    public static async Task<int> PublishAsync(HrmDbContext db, IOrgStructure org, EmploymentApplier applier, Announcement row, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(row.CompanyId, ct).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        row.Status = "published";
        row.PublishedAt = now;
        row.PublishedBy = actor;
        EmploymentApplier.Bump(row, now, actor);
        return await SyncAudienceAsync(db, org, row, today, now, actor, ct).ConfigureAwait(false);
    }

    /// <summary>Adds the people who now meet the rule (and tells them), and marks removed those who no longer do; an acknowledgement stays. Returns the number reached.</summary>
    public static async Task<int> SyncAudienceAsync(HrmDbContext db, IOrgStructure org, Announcement row, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var meet = await EngagementSupport.AudienceAsync(db, org, row.CompanyId, row.AudienceRule.RootElement, today, ct).ConfigureAwait(false);
        var meetIds = meet.Select(a => a.EmploymentId).ToHashSet();
        var existing = await db.Set<AnnouncementAudience>().Where(x => x.AnnouncementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
        var users = await EngagementSupport.UsersAsync(db, meetIds, ct).ConfigureAwait(false);
        var known = existing.ToDictionary(x => x.EmploymentId);
        foreach (var x in existing)
        {
            if (!meetIds.Contains(x.EmploymentId) && x.RemovedAt is null)
            {
                x.RemovedAt = now;
                EmploymentApplier.Bump(x, now, actor);
            }
            else if (meetIds.Contains(x.EmploymentId) && x.RemovedAt is not null)
            {
                x.RemovedAt = null; // came back under the rule
                EmploymentApplier.Bump(x, now, actor);
            }
        }

        foreach (var id in meetIds.Where(id => !known.ContainsKey(id)))
        {
            var user = users.GetValueOrDefault(id);
            db.Add(new AnnouncementAudience
            {
                Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, AnnouncementId = row.Id, EmploymentId = id, UserId = user, AddedOn = today, RowVersion = 1, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor,
            });
            if (user is { } u)
            {
                EngagementSupport.Notify(db, EngagementNames.AnnouncementEvent, EngagementNames.AnnouncementAggregate, row.Id, row.CompanyId, "/announcements/" + row.Id.ToString("D"), u, now, actor, row.Critical);
            }
        }

        return meetIds.Count;
    }
}

/// <summary>
/// Closing a survey or a poll and releasing the held answers (review S1.72c-2 H1, R-1566): the held rows are shuffled and written into the answer tables in one transaction, with
/// new random ids, the system as author and the start of the day, and the holds are deleted. The answer tables therefore show neither the order of arrival nor a transaction number
/// that a person's completion shares. Called by the close endpoints and by the hourly job.
/// </summary>
internal static class EngagementClose
{
    /// <summary>
    /// Locks the survey or poll row so an answer being written waits for the close or is refused by it (review S1.72c-2 R2); false when the row is not open any more.
    /// The respondent takes the row <c>for share</c> and re-checks <c>open</c>; the close takes it <c>for update</c> before it reads the holds, so a hold is never left behind.
    /// </summary>
    public static async Task<bool> LockOpenForCloseAsync(HrmDbContext db, string table, Guid id, CancellationToken ct, string status = "open")
    {
        var sql = (table == "polls" ? "select id as \"Value\" from hrm.polls where id = {0} and status = {1} for update" : "select id as \"Value\" from hrm.surveys where id = {0} and status = {1} for update");
        return (await db.Database.SqlQueryRaw<Guid>(sql, id, status).ToListAsync(ct).ConfigureAwait(false)).Count > 0;
    }

    public static async Task<bool> LockOpenForAnswerAsync(HrmDbContext db, string table, Guid id, CancellationToken ct)
    {
        var sql = table == "polls" ? "select id as \"Value\" from hrm.polls where id = {0} and status = 'open' for share" : "select id as \"Value\" from hrm.surveys where id = {0} and status = 'open' for share";
        return (await db.Database.SqlQueryRaw<Guid>(sql, id).ToListAsync(ct).ConfigureAwait(false)).Count > 0;
    }

    // leftovers: true for the sweep of a survey already closed that still has held sheets (a close that predates the row lock): the same shuffled release, no status change.
    public static async Task CloseSurveyAsync(HrmDbContext db, Survey survey, DateTimeOffset now, Guid actor, IFieldEncryptor enc, int minGroup, CancellationToken ct, bool leftovers = false)
    {
        if (!await LockOpenForCloseAsync(db, "surveys", survey.Id, ct, leftovers ? "closed" : "open").ConfigureAwait(false))
        {
            return; // closed meanwhile by another caller: its release already ran
        }

        var stamp = EngagementRules.DayStamp(now);
        var closeDay = DateOnly.FromDateTime(stamp.UtcDateTime);
        var held = await db.Set<SurveyHold>().Where(h => h.SurveyId == survey.Id).ToListAsync(ct).ConfigureAwait(false);
        var order = held.ToArray();
        System.Security.Cryptography.RandomNumberGenerator.Shuffle(order.AsSpan());
        foreach (var h in order)
        {
            db.Add(new SurveyResponse
            {
                Id = Guid.NewGuid(), CompanyId = survey.CompanyId, SurveyId = survey.Id, Answers = JsonDocument.Parse(HoldSeal.Open(enc, h.Answers, EngagementNames.SurveyHoldAnswersPurpose)),
                Segment = JsonDocument.Parse(HoldSeal.Open(enc, h.Segment, EngagementNames.SurveyHoldSegmentPurpose)), SubmittedOn = closeDay,
                CreatedAt = stamp, CreatedBy = PublicRequestActor.SystemUserId,
            });
        }

        db.RemoveRange(held);
        if (!leftovers)
        {
            survey.Status = "closed";
            survey.MinGroup = minGroup; // the number that holds now stays for its results (R-3351)
            EmploymentApplier.Bump(survey, now, actor);
        }
    }

    public static async Task ClosePollAsync(HrmDbContext db, Poll poll, DateTimeOffset now, Guid actor, IFieldEncryptor enc, int minGroup, CancellationToken ct, bool leftovers = false)
    {
        if (!await LockOpenForCloseAsync(db, "polls", poll.Id, ct, leftovers ? "closed" : "open").ConfigureAwait(false))
        {
            return;
        }

        var stamp = EngagementRules.DayStamp(now);
        var closeDay = DateOnly.FromDateTime(stamp.UtcDateTime);
        var held = await db.Set<PollHold>().Where(h => h.PollId == poll.Id).ToListAsync(ct).ConfigureAwait(false);
        var order = held.ToArray();
        System.Security.Cryptography.RandomNumberGenerator.Shuffle(order.AsSpan());
        foreach (var h in order)
        {
            db.Add(new PollVote
            {
                Id = Guid.NewGuid(), CompanyId = poll.CompanyId, PollId = poll.Id, Choices = JsonDocument.Parse(HoldSeal.Open(enc, h.Choices, EngagementNames.PollHoldChoicesPurpose)), VoterEmploymentId = null, VotedOn = closeDay, CreatedAt = stamp, CreatedBy = PublicRequestActor.SystemUserId,
            });
        }

        db.RemoveRange(held);
        if (!leftovers)
        {
            poll.Status = "closed";
            poll.MinGroup = minGroup; // the number that holds now stays for its results (R-3351)
            EmploymentApplier.Bump(poll, now, actor);
        }
    }
}
