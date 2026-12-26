using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// The trail notice and a person's own side of trails (slice S1.81b, CR-199 Part B; R-1936; the notice pattern of S1.64b). A holder of <c>hrm.trails.configure</c> drafts a version with a text per
/// language (English required) and publishes it; the product adds who sees a trail, in English and Urdu, from the rules in force (R-1949); the one before is superseded and everybody is asked again. The person accepts, declines or withdraws the version they were shown; answers are only
/// added. Accepting starts nothing by itself; withdrawing ends a running session at once.
/// </summary>
internal sealed class TrailNoticeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    ICurrentDevice device,
    IOrgStructure org,
    EmploymentApplier applier,
    TrailGate gate,
    IRoleDirectory roles) : ITrailNoticeService
{
    private readonly TrailWhoSees _who = new(roles);

    public async Task<PeopleResult> ListAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await RefusedAsync(companyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var company = companyId!.Value;
        var rows = await db.Set<TrailNotice>().AsNoTracking().Where(n => n.CompanyId == company).OrderByDescending(n => n.VersionNo).ThenBy(n => n.Language).ToListAsync(ct).ConfigureAwait(false);
        // Each person's last answer only, counted: who answered what is on the people list.
        var answers = (await db.Set<TrailAcknowledgement>().AsNoTracking().Where(a => a.CompanyId == company).Select(a => new { a.Id, a.EmploymentId, a.VersionNo, a.Decision, a.DecidedAt }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(a => a.EmploymentId).Select(g => g.OrderBy(a => a.DecidedAt).ThenBy(a => a.Id).Last()).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            noticeAfter = (await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false))?.NoticeAfter,
            versions = rows.GroupBy(r => r.VersionNo).Select(g => new
            {
                versionNo = g.Key,
                status = g.First().Status,
                publishedAt = g.First().PublishedAt,
                whoSees = g.First().WhoSees?.RootElement, // in English and Urdu, as published; a draft gets it when it is published
                accepted = answers.Count(a => a.VersionNo == g.Key && a.Decision == TrailDecisions.Accepted),
                declined = answers.Count(a => a.VersionNo == g.Key && a.Decision == TrailDecisions.Declined),
                withdrawn = answers.Count(a => a.VersionNo == g.Key && a.Decision == TrailDecisions.Withdrawn),
                texts = g.Select(r => new { id = r.Id, language = r.Language, title = r.Title, body = r.Body }),
            }),
        });
    }

    public async Task<PeopleResult> DraftAsync(TrailNoticeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var ct = cancellationToken;
        if (await RefusedAsync(write.CompanyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var texts = write.Texts ?? [];
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var languages = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            var lang = t?.Language?.Trim().ToLowerInvariant();
            if (lang is null || lang.Length is < 2 or > 3 || !lang.All(char.IsAsciiLetterLower) || !languages.Add(lang))
            {
                errors[$"texts[{i}].language"] = [TrailErrors.LanguageInvalid];
            }

            if (string.IsNullOrWhiteSpace(t?.Title) || t.Title.Trim().Length > 200 || string.IsNullOrWhiteSpace(t.Body) || t.Body.Length > 20000)
            {
                errors[$"texts[{i}]"] = [TrailErrors.TextRequired];
            }
        }

        if (!languages.Contains("en"))
        {
            errors["texts"] = [TrailErrors.EnglishRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = write.CompanyId!.Value;
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            await LockAsync(company, ct).ConfigureAwait(false);
            // A draft is still the author's to change: its language rows are replaced as a set (nothing was shown to anyone).
            var drafts = await db.Set<TrailNotice>().Where(n => n.CompanyId == company && n.Status == "draft").ToListAsync(ct).ConfigureAwait(false);
            var version = drafts.Count > 0 ? drafts[0].VersionNo
                : (await db.Set<TrailNotice>().Where(n => n.CompanyId == company).Select(n => (int?)n.VersionNo).MaxAsync(ct).ConfigureAwait(false) ?? 0) + 1;
            db.RemoveRange(drafts);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.AddRange(texts.Select(t => new TrailNotice
            {
                Id = Guid.CreateVersion7(now), CompanyId = company, VersionNo = version, Language = t.Language!.Trim().ToLowerInvariant(), Title = t.Title!.Trim(), Body = t.Body!, Status = "draft",
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
            }));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { companyId = company, versionNo = version, status = "draft", languages = languages.Order(StringComparer.Ordinal) });
        }, Refusal, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PublishAsync(TrailNoticePublish publish, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(publish);
        var ct = cancellationToken;
        if (await RefusedAsync(publish.CompanyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var company = publish.CompanyId!.Value;
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            await LockAsync(company, ct).ConfigureAwait(false);
            var drafts = await db.Set<TrailNotice>().Where(n => n.CompanyId == company && n.Status == "draft" && (publish.VersionNo == null || n.VersionNo == publish.VersionNo)).ToListAsync(ct).ConfigureAwait(false);
            if (drafts.Count == 0)
            {
                return PeopleResult.Conflict(TrailErrors.NoDraft);
            }

            // R-1949: the notice says who sees a trail as the rules in force have it; the rules are held so they cannot change in between.
            await TrailPolicyWriter.HoldAsync(db, company, ct).ConfigureAwait(false);
            if (await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false) is not { } policy)
            {
                return PeopleResult.Conflict(TrailErrors.RulesMissing);
            }

            var whoSees = await _who.SectionAsync(TrailWhoSees.Of(policy), ct).ConfigureAwait(false);
            foreach (var old in await db.Set<TrailNotice>().Where(n => n.CompanyId == company && n.Status == "published").ToListAsync(ct).ConfigureAwait(false))
            {
                old.Status = "superseded";
                EmploymentApplier.Bump(old, now, actor.UserId);
            }

            foreach (var d in drafts)
            {
                (d.Status, d.PublishedAt, d.PublishedBy, d.WhoSees) = ("published", now, actor.UserId, JsonSerializer.SerializeToDocument(whoSees));
                EmploymentApplier.Bump(d, now, actor.UserId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { companyId = company, versionNo = drafts[0].VersionNo, status = "published", publishedAt = now, whoSees });
        }, Refusal, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> MineAsync(Guid? companyId, string? language, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var (person, failure) = await TrailOwn.EmploymentAsync(db, permissions, actor, companyId, ct).ConfigureAwait(false);
        if (person is null)
        {
            return failure!;
        }

        var now = clock.UtcNow;
        var company = await gate.StateAsync(person.CompanyId, ct).ConfigureAwait(false);
        var zone = await applier.ZoneAsync(person.CompanyId, ct).ConfigureAwait(false);
        var today = await applier.TodayAsync(person.CompanyId, now, ct).ConfigureAwait(false);
        var covering = (await new TrailCoverage(db, org).OfAsync(person, today, zone, ct).ConfigureAwait(false)).Where(c => c.Span.Holds(now)).ToList();
        var decisions = await TrailRows.DecisionsAsync(db, person.Id, ct).ConfigureAwait(false);
        var notices = await TrailRows.NoticesAsync(db, person.CompanyId, ct).ConfigureAwait(false);
        var policy = await TrailRows.PolicyAsync(db, person.CompanyId, ct).ConfigureAwait(false);
        var consents = policy is not null && TrailRules.Consent(notices, decisions, await TrailRows.AskedAgainAsync(db, person.CompanyId, ct).ConfigureAwait(false)).Any(s => s.Holds(now));
        var shown = await NoticeAsync(person.CompanyId, language, ct).ConfigureAwait(false);
        var answered = shown is null || decisions.Count == 0 || decisions[^1].Version != shown.VersionNo ? null : decisions[^1].Decision;
        var session = await db.Set<TrailSession>().AsNoTracking().Where(s => s.EmploymentId == person.Id && s.ClosedAt == null && s.MustCloseAt > now).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (!company.Records || !consents)
        {
            session = null; // nothing is taken now, so no page says that recording runs (R-2150)
        }

        var thisPhone = session is not null && (await device.FactsAsync(ct).ConfigureAwait(false))?.DeviceId == session.DeviceId; // the one phone that may record it (R-1937, R-2270)

        // While a session runs the phone keeps to the rules it was opened under (R-1936).
        var rules = session is null ? policy : await db.Set<TrailPolicy>().AsNoTracking().FirstAsync(p => p.Id == session.PolicyId, ct).ConfigureAwait(false);
        var why = !company.Records ? "off" : covering.Count == 0 ? "not_assigned" : consents ? null : answered is null or TrailDecisions.Accepted ? "not_answered" : answered;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = person.Id,
            companyId = person.CompanyId,
            asOf = now, // the phone reckons a session's latest end from the server's time, never from its own clock (R-2270)
            recorded = why is null, // the next check-in on this person's phone starts a trail
            why,
            assigned = covering.Count > 0,
            assignedUntil = covering.Count == 0 ? (DateOnly?)null : covering.Max(c => c.Version.To).AddDays(-1), // the last day, as a person reads it
            notice = shown is null ? null : new { id = shown.Id, versionNo = shown.VersionNo, language = shown.Language, title = shown.Title, body = shown.Body, whoSees = shown.WhoSees?.RootElement, publishedAt = shown.PublishedAt },
            viewers = policy is null ? [] : await _who.BodyAsync(TrailWhoSees.Of(policy), ct).ConfigureAwait(false), // who sees a trail by the rules in force (R-1949)
            decision = answered,
            decidedAt = answered is null ? (DateTimeOffset?)null : decisions[^1].At,
            rules = rules is null ? null : new
            {
                sampleIntervalMinutes = rules.SampleIntervalMinutes,
                minMovementM = rules.MinMovementM,
                accuracyCeilingM = rules.AccuracyCeilingM,
                maxPointsPerDay = rules.MaxPointsPerDay,
                maxMinutesPerDay = rules.MaxMinutesPerDay,
                retentionDays = rules.RetentionDays,
                batteryFloorPercent = rules.BatteryFloorPercent,
                pauseAllowed = rules.PauseAllowed,
                pausesPerDay = rules.PausesPerDay,
                pauseMaxMinutes = rules.PauseMaxMinutes,
            },
            session = session is null ? null : new { sessionId = session.Id, openedAt = session.OpenedAt, mustCloseAt = session.MustCloseAt, thisPhone },
        });
    }

    public async Task<PeopleResult> DecideAsync(TrailDecisionWrite decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var ct = cancellationToken;
        if (decision.Decision is null || !TrailDecisions.All.Contains(decision.Decision, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["decision"] = [TrailErrors.DecisionInvalid] });
        }

        var (person, failure) = await TrailOwn.EmploymentAsync(db, permissions, actor, decision.CompanyId, ct).ConfigureAwait(false);
        if (person is null)
        {
            return failure!;
        }

        var phone = await device.FactsAsync(ct).ConfigureAwait(false);
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.trail_answer:" + person.Id.ToString("D")}, 0))", ct).ConfigureAwait(false);
            var decisions = await TrailRows.DecisionsAsync(db, person.Id, ct).ConfigureAwait(false);
            var accepted = decisions.Count > 0 && decisions[^1].Decision == TrailDecisions.Accepted;
            var withdrawing = decision.Decision == TrailDecisions.Withdrawn;
            if (withdrawing && !accepted)
            {
                return PeopleResult.Conflict(TrailErrors.NothingToWithdraw);
            }

            // Consent is taken back whatever has been published since; anything else answers the text the person was shown, and that is the current one.
            var version = withdrawing ? decisions[^1].Version : decision.VersionNo ?? 0;
            var shown = await NoticeAsync(person.CompanyId, decision.Language, ct, withdrawing ? version : null).ConfigureAwait(false);
            if (shown is null)
            {
                return PeopleResult.Conflict(TrailErrors.NoNotice);
            }

            if (shown.VersionNo != version)
            {
                return PeopleResult.Conflict(TrailErrors.NotCurrent, new Dictionary<string, object?> { ["versionNo"] = shown.VersionNo });
            }

            var last = decisions.Count > 0 && decisions[^1].Version == version ? decisions[^1].Decision : null;
            if (last == decision.Decision)
            {
                return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = person.Id, versionNo = version, decision = last, decidedAt = decisions[^1].At });
            }

            if (decision.Decision == TrailDecisions.Declined && last == TrailDecisions.Accepted)
            {
                return PeopleResult.Conflict(TrailErrors.WithdrawInstead);
            }

            db.Add(new TrailAcknowledgement
            {
                Id = Guid.CreateVersion7(now), CompanyId = person.CompanyId, EmploymentId = person.Id, NoticeId = shown.Id, VersionNo = version, Language = shown.Language, Decision = decision.Decision,
                DecidedAt = now, DeviceId = phone?.DeviceId, CreatedAt = now, CreatedBy = actor.UserId,
            });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (decision.Decision != TrailDecisions.Accepted)
            {
                await TrailEnding.CloseAsync(db, s => s.EmploymentId == person.Id && s.ClosedAt == null, now, TrailEnds.ConsentWithdrawn, now, actor.UserId, ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Created, Body: new { employmentId = person.Id, versionNo = version, decision = decision.Decision, decidedAt = now });
        }, Refusal, ct).ConfigureAwait(false);
    }

    /// <summary>The published notice (or the given version) in the language asked for, else English.</summary>
    private async Task<TrailNotice?> NoticeAsync(Guid companyId, string? language, CancellationToken ct, int? version = null)
    {
        var rows = await db.Set<TrailNotice>().AsNoTracking().Where(n => n.CompanyId == companyId && (version == null ? n.Status == "published" : n.VersionNo == version && n.PublishedAt != null)).ToListAsync(ct).ConfigureAwait(false);
        var wanted = language?.Trim().ToLowerInvariant();
        return rows.Find(r => r.Language == wanted) ?? rows.Find(r => r.Language == "en") ?? rows.OrderBy(r => r.Language, StringComparer.Ordinal).FirstOrDefault();
    }

    private static PeopleResult? Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "uq_trail_notices_company_id_version_no_language" => PeopleResult.Conflict(SiteErrors.Concurrency),
        "fk_trail_notices_company_id" => PeopleResult.NotFound,
        _ => null,
    };

    private Task<int> LockAsync(Guid company, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.trail_notice:" + company.ToString("D")}, 0))", ct);

    private async Task<PeopleResult?> RefusedAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TrailPermissions.Configure, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return companyId is not { } company ? PeopleResult.Invalid(TrailErrors.CompanyRequired)
            : await caller.CoversCompanyAsync(TrailPermissions.Configure, company, ct).ConfigureAwait(false) ? null : PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
    }
}

/// <summary>The signed-in person's own employment, as the other phone functions find it.</summary>
internal static class TrailOwn
{
    public static async Task<(Employment? Person, PeopleResult? Failure)> EmploymentAsync(HrmDbContext db, IPermissionChecker permissions, ICurrentActor actor, Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(AttendancePermissions.Punch, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && TrailRows.Current.Contains(e.Status) && (companyId == null || e.CompanyId == companyId))
            .OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
        return own.Count == 1 ? (own[0], null) : (null, PeopleResult.Invalid(own.Count == 0 ? AttendanceCaptureService.NoEmployment : AttendanceCaptureService.CompanyRequired));
    }
}
