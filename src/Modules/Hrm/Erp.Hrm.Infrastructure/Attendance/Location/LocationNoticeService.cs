using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>Reads of the current notice version and of a person's acknowledgement, shared by the capture and the notice service.</summary>
internal static class LocationNoticeStore
{
    /// <summary>The version number published for the company now, or null when none is.</summary>
    public static async Task<int?> CurrentVersionAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        await db.Set<LocationNotice>().AsNoTracking().Where(n => n.CompanyId == companyId && n.Status == "published")
            .Select(n => (int?)n.VersionNo).MaxAsync(ct).ConfigureAwait(false);

    public static Task<bool> AcknowledgedAsync(HrmDbContext db, Guid employmentId, int versionNo, CancellationToken ct) =>
        db.Set<LocationAcknowledgement>().AsNoTracking().AnyAsync(a => a.EmploymentId == employmentId && a.VersionNo == versionNo, ct);

    /// <summary>
    /// The version in force at an instant: the highest published at or before it (it may be superseded since). Review S1.64b M2: a punch captured offline under the
    /// version the person had accepted is judged by that version, not by one published while the phone was offline (R-872 as amended).
    /// </summary>
    public static async Task<int?> VersionAtAsync(HrmDbContext db, Guid companyId, DateTimeOffset at, CancellationToken ct) =>
        await db.Set<LocationNotice>().AsNoTracking()
            .Where(n => n.CompanyId == companyId && (n.Status == "published" || n.Status == "superseded") && n.PublishedAt != null && n.PublishedAt <= at)
            .Select(n => (int?)n.VersionNo).MaxAsync(ct).ConfigureAwait(false);

    /// <summary>The person acknowledged that version at or before the instant (a position captured before the acknowledgement stays refused).</summary>
    public static Task<bool> AcknowledgedByAsync(HrmDbContext db, Guid employmentId, int versionNo, DateTimeOffset at, CancellationToken ct) =>
        db.Set<LocationAcknowledgement>().AsNoTracking().AnyAsync(a => a.EmploymentId == employmentId && a.VersionNo == versionNo && a.AcknowledgedAt <= at, ct);
}

/// <summary>Why a published notice no longer says what is done with positions, and since when (X1, R-3333).</summary>
internal sealed record LocationNoticeAge(DateTimeOffset Since, bool PurposeChanged, bool RetentionChanged);

/// <summary>
/// Whether the notice in force is older than what it tells (X1, R-3333; FR-HRM-PRV-06), for the page of the notices and the HR workspace: the purpose register changed after it was published (what is
/// kept, why, how long, who sees it; not the work-time trails, which have a notice of their own, nor the site boundaries, which are nobody's data), or the company now keeps positions for another time
/// than on the day of publication. It is a reminder only: capture goes on by the notice in force, and publishing a new one asks everybody again.
/// </summary>
internal sealed class LocationNoticeAges(HrmDbContext db, IClock clock, ISettingChanges settings)
{
    /// <summary>Codes of the register that this notice does not speak of.</summary>
    private static readonly string[] Elsewhere = ["work_trail", "site_boundaries"];

    public async Task<LocationNoticeAge?> OfAsync(Guid company, CancellationToken ct)
    {
        var published = await db.Set<LocationNotice>().AsNoTracking().Where(n => n.CompanyId == company && n.Status == "published").Select(n => n.PublishedAt).MaxAsync(ct).ConfigureAwait(false);
        if (published is not { } at)
        {
            return null; // without a notice nothing is captured (R-872)
        }

        var now = clock.UtcNow;
        var purpose = await db.Set<LocationPurpose>().AsNoTracking().Where(p => !Elsewhere.Contains(p.Code) && p.ChangedAt > at).Select(p => p.ChangedAt).MaxAsync(ct).ConfigureAwait(false);
        DateTimeOffset? retention = null;
        if ((await settings.ChangeTimesAsync(HrmSettingKeys.HrmAttEvidenceRetentionMonths, company, at, now, ct).ConfigureAwait(false)) is { Count: > 0 } times
            && await MonthsAsync(company, at, ct).ConfigureAwait(false) != await MonthsAsync(company, now, ct).ConfigureAwait(false))
        {
            retention = times[^1];
        }

        DateTimeOffset?[] changes = [purpose, retention];
        return changes.Max() is { } since ? new LocationNoticeAge(since, purpose is not null, retention is not null) : null;
    }

    private async Task<int> MonthsAsync(Guid company, DateTimeOffset at, CancellationToken ct) =>
        await settings.ValueAtAsync(HrmSettingKeys.HrmAttEvidenceRetentionMonths, company, at, ct).ConfigureAwait(false) is { ValueKind: System.Text.Json.JsonValueKind.Number } v && v.TryGetInt32(out var months) ? months : 0;
}

/// <summary>
/// The location notice (slice S1.64b Build item 12; FR-HRM-ATT-43, PRV-06; R-872). HR with <c>hrm.location_notices.manage</c> in the company's scope drafts a version with a
/// text per language (English required, the other enabled languages as written) and publishes it: the version before becomes superseded and everybody must acknowledge
/// the new one before their next punch with a position (a changed purpose or retention asks again). A published text never changes. The employee reads the current
/// version in their language (else English) and acknowledges it once; the acknowledgement is kept with the identity.
/// </summary>
internal sealed class LocationNoticeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    ICurrentDevice device,
    EmploymentApplier applier,
    AttendanceSettingReader settings,
    IPolicyResolver policies,
    LocationNoticeAges ages) : ILocationNoticeService
{
    public const string CompanyRequired = "errors.hrm.location_notice.company_required";
    public const string EnglishRequired = "errors.hrm.location_notice.english_required";
    public const string LanguageInvalid = "errors.hrm.location_notice.language_invalid";
    public const string TextRequired = "errors.hrm.location_notice.text_required";
    public const string NoDraft = "errors.hrm.location_notice.no_draft";
    public const string NotCurrent = "errors.hrm.location_notice.not_current";
    public const string NoNotice = "errors.hrm.location_notice.none";
    public const string DraftExists = "errors.hrm.location_notice.draft_exists";

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public async Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.NoticesRead, cancellationToken).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.NoticesRead, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<LocationNotice>().AsNoTracking().Where(n => n.CompanyId == company).OrderByDescending(n => n.VersionNo).ThenBy(n => n.Language)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var acknowledged = await db.Set<LocationAcknowledgement>().AsNoTracking().Where(a => a.CompanyId == company).GroupBy(a => a.VersionNo)
            .Select(g => new { version = g.Key, count = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            outdated = await ages.OfAsync(company, cancellationToken).ConfigureAwait(false) is { } age ? new { since = age.Since, purposeChanged = age.PurposeChanged, retentionChanged = age.RetentionChanged } : null,
            versions = rows.GroupBy(r => r.VersionNo).Select(g => new
            {
                versionNo = g.Key,
                status = g.First().Status,
                publishedAt = g.First().PublishedAt,
                acknowledgements = acknowledged.FirstOrDefault(a => a.version == g.Key)?.count ?? 0,
                texts = g.Select(r => new { id = r.Id, language = r.Language, title = r.Title, body = r.Body }),
            }),
        });
    }

    public async Task<PeopleResult> DraftAsync(LocationNoticeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await ManagerAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await CompanyExistsAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var texts = write.Texts ?? [];
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var languages = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            var lang = t.Language?.Trim().ToLowerInvariant();
            if (lang is null || lang.Length is < 2 or > 3 || !lang.All(char.IsAsciiLetterLower) || !languages.Add(lang))
            {
                errors[$"texts[{i}].language"] = [LanguageInvalid];
            }

            if (string.IsNullOrWhiteSpace(t.Title) || t.Title.Trim().Length > 200 || string.IsNullOrWhiteSpace(t.Body) || t.Body.Length > 20000)
            {
                errors[$"texts[{i}]"] = [TextRequired];
            }
        }

        if (!languages.Contains("en"))
        {
            errors["texts"] = [EnglishRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var strategy = db.Database.CreateExecutionStrategy();
        PeopleResult? answer = null;
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await LockAsync(company, cancellationToken).ConfigureAwait(false);
            // One draft at a time: a new draft replaces nothing, it is refused while another waits (publish or change that one through a new draft after publishing).
            var drafts = await db.Set<LocationNotice>().Where(n => n.CompanyId == company && n.Status == "draft").ToListAsync(cancellationToken).ConfigureAwait(false);
            int version;
            if (drafts.Count > 0)
            {
                // A draft is still the author's to change: its language rows are replaced as a set (nothing was shown to anyone).
                version = drafts[0].VersionNo;
                db.RemoveRange(drafts);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                version = (await db.Set<LocationNotice>().Where(n => n.CompanyId == company).Select(n => (int?)n.VersionNo).MaxAsync(cancellationToken).ConfigureAwait(false) ?? 0) + 1;
            }

            foreach (var t in texts)
            {
                db.Add(new LocationNotice
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = company,
                    VersionNo = version,
                    Language = t.Language!.Trim().ToLowerInvariant(),
                    Title = t.Title!.Trim(),
                    Body = t.Body!,
                    Status = "draft",
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                });
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Created, Body: new { companyId = company, versionNo = version, status = "draft", languages = languages.Order(StringComparer.Ordinal) });
        }).ConfigureAwait(false);
        return answer!;
    }

    public async Task<PeopleResult> PublishAsync(LocationNoticeAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (action.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await ManagerAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await CompanyExistsAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var strategy = db.Database.CreateExecutionStrategy();
        PeopleResult? answer = null;
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await LockAsync(company, cancellationToken).ConfigureAwait(false);
            var drafts = await db.Set<LocationNotice>().Where(n => n.CompanyId == company && n.Status == "draft" && (action.VersionNo == null || n.VersionNo == action.VersionNo))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            if (drafts.Count == 0)
            {
                answer = PeopleResult.Conflict(NoDraft);
                return;
            }

            foreach (var old in await db.Set<LocationNotice>().Where(n => n.CompanyId == company && n.Status == "published").ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                old.Status = "superseded";
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            foreach (var d in drafts)
            {
                d.Status = "published";
                d.PublishedAt = now;
                d.PublishedBy = actor.UserId;
                EmploymentApplier.Bump(d, now, actor.UserId);
            }

            applier.RaiseFor(LocationNames.NoticePublished, "hrm.location_notices", drafts[0].Id, now, actor.UserId, new { companyId = company, versionNo = drafts[0].VersionNo });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: new { companyId = company, versionNo = drafts[0].VersionNo, status = "published", publishedAt = now });
        }).ConfigureAwait(false);
        return answer!;
    }

    public async Task<PeopleResult> MineAsync(Guid? companyId, string? language, CancellationToken cancellationToken)
    {
        var e = await OwnAsync(companyId, cancellationToken).ConfigureAwait(false);
        if (e.Failure is not null)
        {
            return e.Failure;
        }

        var employment = e.Row!;
        // The app asks for a position only while the company's switch is on (slice item 16; the kernel's mobile policy answer cannot read an HR setting, D-10).
        var enabled = await settings.BoolAsync(HrmSettingKeys.HrmAttLocationEnabled, employment.CompanyId, cancellationToken).ConfigureAwait(false);
        // Review S1.68 M5 (R-1016 as amended): the accuracy the person's location policy of today asks for, so the phone listens until it reaches it (null: no policy).
        int? threshold = null;
        if (enabled)
        {
            var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            var resolution = await policies.ResolveAsync(employment.Id, AttendanceLocationPolicy.PolicyType, today, cancellationToken).ConfigureAwait(false);
            threshold = resolution?.Policy is { } match ? AttendanceLocationPolicy.Parse(match.Parameters).AccuracyThresholdM : null;
        }

        var version = await LocationNoticeStore.CurrentVersionAsync(db, employment.CompanyId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = employment.Id, companyId = employment.CompanyId, locationEnabled = enabled, accuracyThresholdM = threshold, notice = (object?)null, acknowledged = false });
        }

        var rows = await db.Set<LocationNotice>().AsNoTracking().Where(n => n.CompanyId == employment.CompanyId && n.VersionNo == version && n.Status == "published")
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var wanted = language?.Trim().ToLowerInvariant();
        var shown = rows.FirstOrDefault(r => r.Language == wanted) ?? rows.FirstOrDefault(r => r.Language == "en") ?? rows.OrderBy(r => r.Language, StringComparer.Ordinal).First();
        var acknowledgement = await db.Set<LocationAcknowledgement>().AsNoTracking().Where(a => a.EmploymentId == employment.Id && a.VersionNo == version)
            .Select(a => new { a.AcknowledgedAt, a.Language }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            companyId = employment.CompanyId,
            locationEnabled = enabled,
            accuracyThresholdM = threshold,
            notice = new { id = shown.Id, versionNo = shown.VersionNo, language = shown.Language, title = shown.Title, body = shown.Body, publishedAt = shown.PublishedAt },
            acknowledged = acknowledgement is not null,
            acknowledgedAt = acknowledgement?.AcknowledgedAt,
        });
    }

    public async Task<PeopleResult> AcknowledgeAsync(LocationNoticeAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        var e = await OwnAsync(action.CompanyId, cancellationToken).ConfigureAwait(false);
        if (e.Failure is not null)
        {
            return e.Failure;
        }

        var employment = e.Row!;
        var version = await LocationNoticeStore.CurrentVersionAsync(db, employment.CompanyId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return PeopleResult.Conflict(NoNotice);
        }

        if (action.VersionNo != version)
        {
            // The person acknowledges what they were shown; a version published since must be shown and acknowledged instead.
            return PeopleResult.Conflict(NotCurrent, new Dictionary<string, object?> { ["versionNo"] = version });
        }

        var rows = await db.Set<LocationNotice>().AsNoTracking().Where(n => n.CompanyId == employment.CompanyId && n.VersionNo == version).ToListAsync(cancellationToken).ConfigureAwait(false);
        var wanted = action.Language?.Trim().ToLowerInvariant();
        var shown = rows.FirstOrDefault(r => r.Language == wanted) ?? rows.FirstOrDefault(r => r.Language == "en") ?? rows.OrderBy(r => r.Language, StringComparer.Ordinal).First();
        var phone = await device.FactsAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into hrm.location_acknowledgements (id, company_id, employment_id, notice_id, version_no, language, acknowledged_at, device_id, created_at, created_by)
            values ({Guid.CreateVersion7(now)}, {employment.CompanyId}, {employment.Id}, {shown.Id}, {version.Value}, {shown.Language}, {now}, {phone?.DeviceId}, {now}, {actor.UserId})
            on conflict (employment_id, version_no) do nothing
            """, cancellationToken).ConfigureAwait(false);
        var at = inserted == 1 ? now : await db.Set<LocationAcknowledgement>().AsNoTracking().Where(a => a.EmploymentId == employment.Id && a.VersionNo == version)
            .Select(a => a.AcknowledgedAt).FirstAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(inserted == 1 ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new { employmentId = employment.Id, versionNo = version, language = shown.Language, acknowledgedAt = at });
    }

    /// <summary>The manage right in the company's scope, for a company of this customer (an unknown company is answered as not found by the callers).</summary>
    private async Task<bool> ManagerAsync(Guid company, CancellationToken ct) =>
        await permissions.HasPermissionAsync(LocationPermissions.NoticesManage, ct).ConfigureAwait(false)
        && await caller.CoversCompanyAsync(LocationPermissions.NoticesManage, company, ct).ConfigureAwait(false);

    private async Task<bool> CompanyExistsAsync(Guid company, CancellationToken ct) =>
        (await db.Database.SqlQuery<Guid>($"select id as \"Value\" from org.companies where id = {company} and not is_deleted").ToListAsync(ct).ConfigureAwait(false)).Count > 0;

    private Task<int> LockAsync(Guid company, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.location_notice:" + company.ToString("D")}, 0))", ct);

    private async Task<(Employment? Row, PeopleResult? Failure)> OwnAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var query = db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == actor.UserId && CurrentStatuses.Contains(x.Status));
        if (companyId is { } wanted)
        {
            query = query.Where(x => x.CompanyId == wanted);
        }

        var found = await query.OrderBy(x => x.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
        return found.Count switch
        {
            0 => (null, PeopleResult.Invalid(AttendanceCaptureService.NoEmployment)),
            1 => (found[0], null),
            _ => (null, PeopleResult.Invalid(AttendanceCaptureService.CompanyRequired)),
        };
    }
}
