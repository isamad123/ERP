using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Talent pools (slice S1.66 Build item 19; FR-HRM-REC-12, BR-12). A pool is a company's named list. A candidate joins only on a talent-pool consent of theirs that was given and is in
/// force (the newest record of the candidate and of every row merged into them is a given one that has not run out; the member keeps the consent row it rests on, a database rule),
/// and leaves at once when they withdraw it (the careers page removes the membership in the same transaction), when it runs out (the retention job) or when they are erased. Reads
/// follow <c>merged_into_id</c> (R-936): a member whose candidate was merged into another shows the kept candidate. Search by skill, past role and place covers only the candidates who
/// applied in a company the caller's data scope reaches, and only members whose consent is in force; a result shows the name and the typed profile, never a contact value or the
/// identifier. The caller needs <c>hrm.candidates.read</c> to see the names.
/// </summary>
internal sealed class TalentPoolService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    CandidateRetention retention,
    ISensitiveAccessLog accessLog,
    IFieldAccess fields) : ITalentPoolService
{
    public const string PoolUnknown = "errors.hrm.pool.unknown";
    public const string NoConsent = "errors.hrm.pool.no_consent";
    public const string CodeUsed = "errors.hrm.pool.code_used";
    public const string AlreadyMember = "errors.hrm.pool.already_member";

    /// <summary>The most members one list or search looks at (a pool larger than this is read in its first part by member id; the customer narrows it by pool).</summary>
    public const int MaxMembers = 5000;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PoolsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.TalentPoolsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var pools = await scope.ApplyAsync(db.Set<TalentPool>().AsNoTracking().Where(p => !p.IsDeleted), TalentPoolAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await pools.OrderBy(p => p.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(p => p.Id).ToList();
        var counts = await db.Set<TalentPoolMember>().AsNoTracking().Where(m => ids.Contains(m.PoolId) && m.RemovedAt == null).GroupBy(m => m.PoolId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(p => new { id = p.Id, companyId = p.CompanyId, code = p.Code, name = p.NameI18n.RootElement.Clone(), members = counts.FirstOrDefault(c => c.Key == p.Id)?.N ?? 0, rowVersion = p.RowVersion }),
        });
    }

    public async Task<PeopleResult> CreateAsync(TalentPoolWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.TalentPoolsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var code = write.Code?.Trim();
        var name = write.Name?.Trim();
        if (!OfferRules.ValidCode(code))
        {
            errors["code"] = [string.IsNullOrEmpty(code) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        if (string.IsNullOrEmpty(name) || name.Length > 200 || name.Any(char.IsControl))
        {
            errors["name"] = [string.IsNullOrEmpty(name) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        if (write.CompanyId is null)
        {
            errors["companyId"] = [RecruitmentErrors.Required];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var pool = new TalentPool
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = write.CompanyId!.Value,
            Code = code!,
            NameI18n = JsonSerializer.SerializeToDocument(new Dictionary<string, string> { ["en"] = name!, ["ur"] = name! }),
            IsActive = true,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(pool, TalentPoolAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            db.Add(pool);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = pool.Id, companyId = pool.CompanyId, code = pool.Code, name = write.Name!.Trim(), rowVersion = pool.RowVersion });
        }, pg => pg.ConstraintName?.StartsWith("uq_talent_pools", StringComparison.Ordinal) == true ? PeopleResult.Conflict(CodeUsed) : null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> MembersAsync(Guid poolId, PoolSearch search, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (!await ReadAllowedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var pool = await db.Set<TalentPool>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == poolId && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (pool is null || !await scope.AllowsAsync(pool, TalentPoolAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return await ListAsync(search with { PoolId = poolId }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SearchAsync(PoolSearch search, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(search);
        if (!await ReadAllowedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await ListAsync(search, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AddAsync(Guid poolId, PoolMemberWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.TalentPoolsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.CandidateId is not { } candidateId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["candidateId"] = [RecruitmentErrors.Required] });
        }

        var note = write.Note?.Trim();
        if (note is { Length: > 500 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [RecruitmentErrors.TooLong] });
        }

        var pool = await db.Set<TalentPool>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == poolId && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (pool is null || !await scope.AllowsAsync(pool, TalentPoolAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        var group = await retention.GroupAsync(candidateId, cancellationToken).ConfigureAwait(false);
        var seen = await InScopeAsync(group, cancellationToken).ConfigureAwait(false);
        if (!seen)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, candidateId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var consent = await db.Set<CandidateConsent>().AsNoTracking().Where(c => group.Contains(c.CandidateId) && c.Kind == RecruitmentCodes.PoolConsent)
            .OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (consent is not { Action: RecruitmentCodes.Given } || (consent.ExpiresAt is not null && consent.ExpiresAt <= now))
        {
            return PeopleResult.Conflict(NoConsent);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var existing = await db.Set<TalentPoolMember>().FirstOrDefaultAsync(m => m.PoolId == poolId && group.Contains(m.CandidateId), cancellationToken).ConfigureAwait(false);
            if (existing is { RemovedAt: null })
            {
                return PeopleResult.Conflict(AlreadyMember);
            }

            if (existing is not null)
            {
                db.Remove(existing); // a removed membership is replaced by the new one (the change log keeps the history)
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            var member = new TalentPoolMember
            {
                Id = Guid.CreateVersion7(now),
                PoolId = poolId,
                CandidateId = consent.CandidateId,
                ConsentId = consent.Id,
                ReviewAt = write.ReviewAt,
                Note = string.IsNullOrEmpty(note) ? null : note,
                AddedBy = actor.UserId,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(member);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = member.Id, poolId, candidateId = group[0], reviewAt = member.ReviewAt, consentExpiresAt = consent.ExpiresAt });
        }, pg => pg.ConstraintName == "ck_talent_pool_members_rules" ? PeopleResult.Conflict(NoConsent) : null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RemoveAsync(Guid poolId, Guid candidateId, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.TalentPoolsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var pool = await db.Set<TalentPool>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == poolId && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (pool is null || !await scope.AllowsAsync(pool, TalentPoolAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var reason = action.Reason?.Trim();
        if (reason is { Length: > OfferRules.ReasonLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [RecruitmentErrors.TooLong] });
        }

        var group = await retention.GroupAsync(candidateId, cancellationToken).ConfigureAwait(false);
        var member = await db.Set<TalentPoolMember>().FirstOrDefaultAsync(m => m.PoolId == poolId && group.Contains(m.CandidateId) && m.RemovedAt == null, cancellationToken).ConfigureAwait(false);
        if (member is null)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, candidateId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        member.RemovedAt = clock.UtcNow;
        member.RemovedReason = string.IsNullOrEmpty(reason) ? "removed" : reason;
        EmploymentApplier.Bump(member, member.RemovedAt.Value, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }

    private async Task<bool> ReadAllowedAsync(CancellationToken ct) =>
        await permissions.HasPermissionAsync(RecruitmentPermissions.TalentPoolsRead, ct).ConfigureAwait(false) && await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, ct).ConfigureAwait(false);

    /// <summary>Whether the caller's data scope reaches an application of the candidate (or a row merged with them).</summary>
    private async Task<bool> InScopeAsync(List<Guid> group, CancellationToken ct)
    {
        var applications = await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking().Where(a => group.Contains(a.CandidateId)), ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, ct).ConfigureAwait(false);
        return await applications.AnyAsync(ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult> ListAsync(PoolSearch search, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var (page, size) = RecruitmentSupport.Paging(search.Page, search.PageSize);
        var skill = Term(search.Skill);
        var role = Term(search.Role);
        var place = Term(search.Location);
        if (skill is { Length: > 100 } || role is { Length: > 100 } || place is { Length: > 100 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["search"] = [RecruitmentErrors.TooLong] });
        }

        var pools = await scope.ApplyAsync(db.Set<TalentPool>().AsNoTracking().Where(p => !p.IsDeleted), TalentPoolAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var members = await (from m in db.Set<TalentPoolMember>().AsNoTracking().Where(m => m.RemovedAt == null)
                             join p in pools on m.PoolId equals p.Id
                             join k in db.Set<CandidateConsent>().AsNoTracking() on m.ConsentId equals k.Id
                             where (k.ExpiresAt == null || k.ExpiresAt > now) && (search.PoolId == null || m.PoolId == search.PoolId)
                             orderby m.Id
                             select new { Member = m, Pool = p }).Take(MaxMembers).ToListAsync(ct).ConfigureAwait(false);
        if (members.Count == 0)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { total = 0, page, pageSize = size, items = Array.Empty<object>() });
        }

        // A handful of queries for the whole list (R-1179): the groups of merged candidates, the newest pool record of each, the candidates the caller's scope reaches, the kept candidates.
        var groups = await retention.GroupsOfAsync([.. members.Select(x => x.Member.CandidateId)], ct).ConfigureAwait(false);
        var inForce = await retention.PoolsInForceAsync([.. groups.Values.DistinctBy(g => g[0])], now, ct).ConfigureAwait(false);
        var allIds = groups.Values.SelectMany(g => g).Distinct().ToList();
        var applications = await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking().Where(a => allIds.Contains(a.CandidateId)), ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, ct).ConfigureAwait(false);
        var reached = (await applications.Select(a => a.CandidateId).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        // Who applied for the same posting as the caller is not theirs to look at as staff (R-3959).
        var own = await OwnApplications.PostingsAsync(db, actor.UserId, ct).ConfigureAwait(false);
        var rivals = own.Count == 0 ? [] : (await db.Set<JobApplication>().AsNoTracking().Where(a => allIds.Contains(a.CandidateId) && own.Contains(a.PostingId)).Select(a => a.CandidateId).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var keptIds = groups.Values.Select(g => g[0]).Distinct().ToList();
        var kept = await db.Set<Candidate>().AsNoTracking().Where(c => keptIds.Contains(c.Id) && c.AnonymisedAt == null).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        // The candidate's fields follow the field plan of the applications the caller reaches (review S1.66c M2, R-1317); a field the role hides is absent and never matches a search term.
        var maps = await CandidateFieldReads.MapsAsync(db, fields, scope, allIds, ct).ConfigureAwait(false);
        var items = new List<object>();
        var shapedRows = new List<JsonObject>();
        var shapedMaps = new List<FieldAccessMap>();
        foreach (var x in members)
        {
            var group = groups[x.Member.CandidateId];
            if (!inForce[group[0]] || !group.Any(reached.Contains) || group.Any(rivals.Contains) || !kept.TryGetValue(group[0], out var candidate))
            {
                continue;
            }

            // Reads follow the merge: the kept candidate is the one shown (R-936).
            var map = FieldAccessMap.Merge([.. group.Where(maps.ContainsKey).Select(g => maps[g])]);
            var shaped = FieldShaping.Shape(new JsonObject { ["id"] = candidate.Id, ["firstName"] = candidate.FirstName, ["lastName"] = candidate.LastName, ["city"] = candidate.City }, CandidateAccess.Fields, map);
            var city = map.Of("city") >= FieldAccessLevel.ReadOnly ? candidate.City : null;
            var profile = map.Of("profile") >= FieldAccessLevel.ReadOnly ? candidate.Profile?.RootElement : null;
            if (!Matches(profile, "skills", skill) || !Matches(profile, "experience", role) || (place is not null && !(city ?? string.Empty).Contains(place, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            shaped["profile"] = profile is null ? null : JsonNode.Parse(profile.Value.GetRawText());
            shapedRows.Add(shaped);
            shapedMaps.Add(map);
            items.Add(new
            {
                memberId = x.Member.Id, poolId = x.Pool.Id, poolCode = x.Pool.Code, candidateId = candidate.Id, name = CandidateFieldReads.NameOf(shaped), city = shaped["city"]?.GetValue<string>(),
                skills = List(profile, "skills"), experience = List(profile, "experience"), reviewAt = x.Member.ReviewAt, addedAt = x.Member.CreatedAt,
            });
        }

        if (items.Count > 0)
        {
            var shown = CandidateFieldReads.Shown(shapedRows, shapedMaps);
            if (shown.Count > 0)
            {
                await accessLog.RecordAsync("hrm.candidates", null, shown, "view", items.Count, ct).ConfigureAwait(false); // review S1.66c M2: only what was shown is logged
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { total = items.Count, page, pageSize = size, items = items.Skip((page - 1) * size).Take(size) });
    }

    private static string? Term(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Matches(JsonElement? profile, string key, string? term) =>
        term is null || List(profile, key).Any(s => s.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static List<string> List(JsonElement? profile, string key) =>
        profile is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? [.. v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)]
            : [];
}
