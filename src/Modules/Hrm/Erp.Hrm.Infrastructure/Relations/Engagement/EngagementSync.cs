using Erp.Hrm.Contracts.Relations;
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
