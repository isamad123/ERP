using Erp.Hrm.Application.Generated;
using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

internal sealed partial class EngagementService
{
    private static object Body(Announcement a, int? reached = null, int? acknowledged = null) => new
    {
        id = a.Id, companyId = a.CompanyId, title = a.Title, body = a.Body, status = a.Status, requiresAck = a.RequiresAck, critical = a.Critical,
        audienceRule = a.AudienceRule.RootElement.Clone(), publishAt = a.PublishAt, expiresAt = a.ExpiresAt, publishedAt = a.PublishedAt, rowVersion = a.RowVersion,
        reached, acknowledged,
    };

    public async Task<PeopleResult> AnnouncementsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(companyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>()); // a company that is not the caller's answers like one with nothing in it
        }

        var rows = await (await InScopeAsync(db.Set<Announcement>().AsNoTracking(), AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false)).Where(a => a.CompanyId == company).OrderByDescending(a => a.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(r => r.Id).ToList();
        var counts = await db.Set<AnnouncementAudience>().AsNoTracking().Where(x => ids.Contains(x.AnnouncementId) && x.RemovedAt == null)
            .GroupBy(x => x.AnnouncementId).Select(g => new { Id = g.Key, Reached = g.Count(), Acked = g.Count(x => x.AcknowledgedAt != null) }).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(r => Body(r, counts.TryGetValue(r.Id, out var c) ? c.Reached : 0, counts.TryGetValue(r.Id, out var d) ? d.Acked : 0)));
    }

    private async Task<(Announcement? Row, PeopleResult? Refusal)> BuildAnnouncementAsync(AnnouncementWrite write, Announcement? existing, Guid company, CancellationToken ct)
    {
        var title = Clean(write.Title, EngagementRules.MaxTitle);
        var text = RichText.Sanitize(write.Body);
        if (title is null)
        {
            return (null, PeopleResult.Invalid(TitleInvalid));
        }

        if (string.IsNullOrWhiteSpace(text) || text.Length > EngagementRules.MaxBody)
        {
            return (null, PeopleResult.Invalid(BodyInvalid));
        }

        var (rule, valid) = CheckRule(write.AudienceRule);
        if (!valid)
        {
            return (null, PeopleResult.Invalid(AudienceInvalid));
        }

        var critical = write.Critical ?? false;
        var ack = critical || (write.RequiresAck ?? false);
        if (write.PublishAt is { } at && write.ExpiresAt is { } end && end <= at)
        {
            return (null, PeopleResult.Invalid(ScheduleInvalid));
        }

        if (write.ExpiresAt is { } expires && expires <= Now())
        {
            return (null, PeopleResult.Invalid(ScheduleInvalid));
        }

        var now = Now();
        var row = existing ?? new Announcement { Id = Guid.CreateVersion7(now), CompanyId = company, Status = "draft", CreatedAt = now, CreatedBy = actor.UserId };
        row.Title = title;
        row.Body = text;
        row.AudienceRule = JsonSerializer.SerializeToDocument(rule);
        row.RequiresAck = ack;
        row.Critical = critical;
        row.PublishAt = write.PublishAt;
        row.ExpiresAt = write.ExpiresAt;
        return (row, null);
    }

    public async Task<PeopleResult> CreateAnnouncementAsync(AnnouncementWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        var (row, refusal) = await BuildAnnouncementAsync(write, null, company, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return refusal!;
        }

        EmploymentApplier.Bump(row, Now(), actor.UserId);
        row.RowVersion = 1;
        if (!await AllowedAsync(row, AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    public async Task<PeopleResult> UpdateAnnouncementAsync(Guid id, AnnouncementWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Announcement>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != "draft")
        {
            return PeopleResult.Conflict(NotDraft); // a published announcement never changes: withdraw it and write a new one (FR-XM-05)
        }

        var (changed, refusal) = await BuildAnnouncementAsync(write, row, row.CompanyId, cancellationToken).ConfigureAwait(false);
        if (changed is null)
        {
            return refusal!;
        }

        EmploymentApplier.Bump(row, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    public async Task<PeopleResult> PublishAnnouncementAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Announcement>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != "draft")
        {
            return PeopleResult.Conflict(NotDraft);
        }

        var now = Now();
        if (row.ExpiresAt is { } end && end <= now)
        {
            return PeopleResult.Invalid(Expired);
        }

        var reached = await EngagementSync.PublishAsync(db, org, applier, row, now, actor.UserId, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row, reached, 0));
    }

    public async Task<PeopleResult> WithdrawAnnouncementAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Announcement>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "withdrawn")
        {
            return Done(Body(row));
        }

        row.Status = "withdrawn";
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(Body(row));
    }

    public async Task<PeopleResult> TrackingAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Announcement>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, AnnouncementAccess.Scope, "manage", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var readable = await InScopeAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, "read", cancellationToken).ConfigureAwait(false);
        var audience = await db.Set<AnnouncementAudience>().AsNoTracking().Where(x => x.AnnouncementId == id && x.RemovedAt == null && readable.Any(e => e.Id == x.EmploymentId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var acked = audience.Count(x => x.AcknowledgedAt != null);
        var pendingIds = audience.Where(x => x.AcknowledgedAt == null).Select(x => x.EmploymentId).ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => pendingIds.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo }).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        return Done(new
        {
            announcementId = id,
            reached = audience.Count,
            acknowledged = acked,
            percent = EngagementRules.Percent(acked, audience.Count),
            notAcknowledged = audience.Where(x => x.AcknowledgedAt == null).OrderBy(x => numbers.GetValueOrDefault(x.EmploymentId), StringComparer.Ordinal)
                .Select(x => new { employmentId = x.EmploymentId, employeeNo = numbers.GetValueOrDefault(x.EmploymentId), reminders = x.RemindersSent, lastRemindedOn = x.LastRemindedOn }),
        });
    }

    public async Task<PeopleResult> MyAnnouncementsAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return Done(Array.Empty<object>());
        }

        var now = Now();
        var rows = await (from x in db.Set<AnnouncementAudience>().AsNoTracking()
                          join a in db.Set<Announcement>().AsNoTracking() on x.AnnouncementId equals a.Id
                          where x.EmploymentId == own.Id && x.RemovedAt == null && a.Status == "published" && (a.ExpiresAt == null || a.ExpiresAt > now)
                          orderby a.PublishedAt descending
                          select new { a.Id, a.Title, a.Body, a.Critical, a.RequiresAck, a.PublishedAt, a.ExpiresAt, x.AcknowledgedAt }).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows);
    }

    public async Task<PeopleResult> AcknowledgeAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.AnnouncementsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        var now = Now();
        var row = own is null ? null : await (from x in db.Set<AnnouncementAudience>()
                                              join a in db.Set<Announcement>() on x.AnnouncementId equals a.Id
                                              where x.AnnouncementId == id && x.EmploymentId == own.Id && x.RemovedAt == null && a.Status == "published" && (a.ExpiresAt == null || a.ExpiresAt > now)
                                              select x).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.AcknowledgedAt is null)
        {
            row.AcknowledgedAt = now;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Done(new { announcementId = id, acknowledgedAt = row.AcknowledgedAt });
    }
}
