using System.Text;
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
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Candidates and applications as staff see them (slice S1.66 Build items 3, 4 and 6; FR-HRM-REC-03, REC-04, REC-05, GHR-02). A candidate belongs to no company,
/// so a reader reaches one only through an application in their data scope (company and unit of the posting); a candidate with no such application is "not
/// found". Personal values are shaped by field security (the R-534 baseline roles mask and hide them; R-610) and every answer that shows one unmasked is
/// access-logged. The sealed identifier is never in a list or a record answer: only its kind and last four characters (class restricted), and the whole number
/// through <see cref="RevealIdAsync"/> with its own permission, logged every time. A knockout only puts an application in the review queue; the recruiter keeps or
/// rejects it with a reason (R-699).
/// </summary>
internal sealed class CandidateService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider encryptors,
    IRecordFiles files,
    CandidateRetention retention,
    ApplicationFlow flow) : ICandidateService
{
    public const string NationalIdPurpose = "hrm.candidates.national_id";
    private const int ReasonLength = 500;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CandidatesAsync(CandidateQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (query.PostingId is { } asked && own.Contains(asked))
        {
            return PeopleResult.Forbidden(RecruitmentErrors.OwnPosting);
        }

        // Who applied for a posting does not read its other applicants as staff (R-3959): they are left out of the list, whatever else they applied for.
        var applications = await ScopedApplicationsAsync(query.CompanyId, query.PostingId, null, null, cancellationToken, RecruitmentPermissions.CandidatesRead).ConfigureAwait(false);
        var candidates = db.Set<Candidate>().AsNoTracking().Where(c => applications.Any(a => a.CandidateId == c.Id));
        if (own.Count > 0)
        {
            candidates = candidates.Where(c => !db.Set<JobApplication>().Any(a => a.CandidateId == c.Id && own.Contains(a.PostingId)));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            if (term.Length > 100)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["search"] = [RecruitmentErrors.TooLong] });
            }

            var pattern = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(term);
            var email = RecruitmentRules.NormalizeEmail(term);
            candidates = candidates.Where(c => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(c.FirstName + " " + c.LastName), pattern, "\\") || (email != null && c.Email == email));
        }

        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var total = await candidates.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await candidates.OrderByDescending(c => c.LastAppliedAt).ThenBy(c => c.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(c => c.Id).ToList();
        var inView = await applications.Where(a => ids.Contains(a.CandidateId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var maps = await CandidateMapsAsync(inView, cancellationToken).ConfigureAwait(false);
        var access = rows.Select(c => maps[c.Id]).ToList();
        var shaped = rows.Select((c, i) =>
        {
            var o = FieldShaping.Shape(CandidateJson(c), CandidateAccess.Fields, access[i]);
            o["applications"] = inView.Count(a => a.CandidateId == c.Id);
            return o;
        }).ToList();
        await LogAsync(CandidateAccess.Fields, shaped, access, null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page, pageSize = size, items = shaped });
    }

    public async Task<PeopleResult> CandidateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var applications = await (await ScopedApplicationsAsync(null, null, null, null, cancellationToken, RecruitmentPermissions.CandidatesRead).ConfigureAwait(false))
            .Where(a => a.CandidateId == id).OrderByDescending(a => a.SubmittedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var candidate = applications.Count == 0 ? null : await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (candidate is null)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, id, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var access = (await CandidateMapsAsync(applications, cancellationToken).ConfigureAwait(false))[candidate.Id];
        var shaped = FieldShaping.Shape(CandidateJson(candidate), CandidateAccess.Fields, access);
        await LogAsync(CandidateAccess.Fields, [shaped], [access], candidate.Id, cancellationToken).ConfigureAwait(false);
        var postingIds = applications.Select(a => a.PostingId).ToList();
        var titles = await db.Set<JobPosting>().AsNoTracking().Where(p => postingIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Title, cancellationToken).ConfigureAwait(false);
        // Rows merged with this one count as the same person (R-936): their consents and withdrawals are told too, as the candidate's own copy does (S1.100, R-3143).
        // A consent given with an application follows that application's scope; a withdrawal is always told, because it ends every earlier consent of its kind (R-3160).
        var group = await retention.GroupAsync(id, cancellationToken).ConfigureAwait(false);
        var seen = applications.Select(a => (Guid?)a.Id).ToList();
        var consents = await db.Set<CandidateConsent>().AsNoTracking()
            .Where(c => group.Contains(c.CandidateId) && (c.ApplicationId == null || c.Action == RecruitmentCodes.WithdrawnAction || seen.Contains(c.ApplicationId))).OrderBy(c => c.GivenAt).ThenBy(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        shaped["applicationsInView"] = new JsonArray([.. applications.Select(a => (JsonNode)new JsonObject
        {
            ["id"] = a.Id, ["postingId"] = a.PostingId, ["postingTitle"] = titles.GetValueOrDefault(a.PostingId), ["status"] = a.Status, ["submittedAt"] = a.SubmittedAt, ["reviewNeeded"] = a.ReviewNeeded && a.ReviewedAt == null,
        })]);
        shaped["consents"] = new JsonArray([.. consents.Select(c => (JsonNode)new JsonObject
        {
            ["kind"] = c.Kind, ["action"] = c.Action, ["noticeVersion"] = c.NoticeVersion, ["givenAt"] = c.GivenAt, ["expiresAt"] = c.ExpiresAt, ["channel"] = c.Channel,
        })]);
        return new PeopleResult(PeopleOutcome.Done, Body: shaped);
    }

    public async Task<PeopleResult> RevealIdAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRevealId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var inView = await (await ScopedApplicationsAsync(null, null, null, null, cancellationToken, RecruitmentPermissions.CandidatesRead, RecruitmentPermissions.CandidatesRevealId).ConfigureAwait(false))
            .Where(a => a.CandidateId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var candidate = inView.Count == 0 ? null : await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        if (candidate is null)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, id, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var access = (await CandidateMapsAsync(inView, cancellationToken).ConfigureAwait(false))[candidate.Id];
        if (access.Of("national_id_last4") < FieldAccessLevel.ReadOnly)
        {
            return PeopleResult.Forbidden();
        }

        string? value = null;
        if (candidate.NationalId is { } sealedValue)
        {
            var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            value = Encoding.UTF8.GetString(enc.Decrypt(sealedValue, NationalIdPurpose));
        }

        await accessLog.RecordAsync(CandidateAccess.Fields.Resource, candidate.Id, ["national_id"], "view", 1, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { kind = candidate.NationalIdKind, value });
    }

    public async Task<PeopleResult> ApplicationsAsync(ApplicationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (query.PostingId is { } asked && own.Contains(asked))
        {
            return PeopleResult.Forbidden(RecruitmentErrors.OwnPosting);
        }

        var rows = (await ScopedApplicationsAsync(query.CompanyId, query.PostingId, query.Status, query.ReviewNeeded, cancellationToken).ConfigureAwait(false)).Where(a => !own.Contains(a.PostingId)); // R-3959
        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var list = await (from a in rows
                          join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                          join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                          orderby a.SubmittedAt descending, a.Id
                          select new { a, c, p.Title }).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var canNames = await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false);
        var named = canNames ? await scope.CoveredAsync(db.Set<JobApplication>().AsNoTracking(), list.Select(x => x.a.Id), RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false) : [];
        var access = canNames ? await MapsAsync(CandidateAccess.Fields, [.. list.Select(x => x.a)], cancellationToken).ConfigureAwait(false) : null;
        var shapedCandidates = new List<JsonObject>();
        var shapedAccess = new List<FieldAccessMap>();
        var items = list.Select((x, i) =>
        {
            var o = ApplicationJson(x.a, x.Title);
            if (access is not null && named.Contains(x.a.Id))
            {
                var person = FieldShaping.Shape(new JsonObject { ["id"] = x.c.Id, ["firstName"] = x.c.FirstName, ["lastName"] = x.c.LastName }, CandidateAccess.Fields, access[i]);
                shapedCandidates.Add(person);
                shapedAccess.Add(access[i]);
                o["candidate"] = person;
            }

            return o;
        }).ToList();
        if (access is not null)
        {
            await LogAsync(CandidateAccess.Fields, shapedCandidates, shapedAccess, null, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page, pageSize = size, items });
    }

    public async Task<PeopleResult> ApplicationAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ApplicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, row.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == row.PostingId, cancellationToken).ConfigureAwait(false);
        var body = ApplicationJson(row, posting.Title);
        if (await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(row, ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false))
        {
            var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == row.CandidateId, cancellationToken).ConfigureAwait(false);
            var access = (await MapsAsync(CandidateAccess.Fields, [row], cancellationToken).ConfigureAwait(false))[0];
            var shaped = FieldShaping.Shape(CandidateJson(candidate), CandidateAccess.Fields, access);
            await LogAsync(CandidateAccess.Fields, [shaped], [access], candidate.Id, cancellationToken).ConfigureAwait(false);
            body["candidate"] = shaped;

            var answerAccess = (await MapsAsync(ApplicationAnswerAccess.Fields, [row], cancellationToken).ConfigureAwait(false))[0];
            var answers = await (from a in db.Set<ApplicationAnswer>().AsNoTracking()
                                 join q in db.Set<PostingQuestion>().AsNoTracking() on a.QuestionId equals q.Id
                                 where a.ApplicationId == row.Id
                                 orderby q.SortOrder
                                 select new { a, q }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var shapedAnswers = answers.Select(x => FieldShaping.Shape(new JsonObject
            {
                ["id"] = x.a.Id, ["questionId"] = x.q.Id, ["kind"] = x.q.Kind, ["question"] = JsonNode.Parse(x.q.TextI18n.RootElement.GetRawText()),
                ["value"] = x.a.Value is null ? null : JsonNode.Parse(x.a.Value.RootElement.GetRawText()), ["fileId"] = x.a.FileId,
            }, ApplicationAnswerAccess.Fields, answerAccess)).ToList();
            await LogAsync(ApplicationAnswerAccess.Fields, shapedAnswers, [.. shapedAnswers.Select(_ => answerAccess)], row.Id, cancellationToken).ConfigureAwait(false);
            body["answers"] = new JsonArray([.. shapedAnswers]);
            var stored = await files.CurrentDetailsAsync(RecruitmentNames.ApplicationOwnerType, row.Id, null, cancellationToken).ConfigureAwait(false);
            var kinds = await db.Set<ApplicationFile>().AsNoTracking().Where(f => f.ApplicationId == row.Id).ToDictionaryAsync(f => f.FileId, f => f.Kind, cancellationToken).ConfigureAwait(false);
            body["files"] = new JsonArray([.. stored.Select(f => (JsonNode)new JsonObject
            {
                ["id"] = f.Id, ["kind"] = kinds.GetValueOrDefault(f.Id), ["fileName"] = f.FileName, ["contentType"] = f.ContentType, ["sizeBytes"] = f.SizeBytes, ["status"] = f.Status,
            })]);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    public async Task<PeopleResult> ReviewAsync(Guid id, ApplicationReview review, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = review.Reason?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (review.Decision is not ("keep" or "reject"))
        {
            errors["decision"] = [RecruitmentErrors.Invalid];
        }

        if (string.IsNullOrEmpty(reason) || reason.Length > ReasonLength)
        {
            errors["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        if (review.RowVersion is null)
        {
            errors["rowVersion"] = [RecruitmentErrors.Required];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {id} for update", cancellationToken).ConfigureAwait(false);
            var row = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
            if (row is null || !await scope.AllowsAsync(row, ApplicationAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, row.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (row.RowVersion != review.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            if (row.Status != RecruitmentCodes.Active)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotActive);
            }

            if (!row.ReviewNeeded || row.ReviewedAt is not null)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotInReview);
            }

            var now = clock.UtcNow;
            row.ReviewedAt = now;
            row.ReviewedBy = actor.UserId;
            if (review.Decision == "reject")
            {
                row.Status = RecruitmentCodes.Rejected;
                row.DispositionReason = reason;
                await flow.TellRejectedAsync(row, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                row.DispositionReason = null;
            }

            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: ApplicationJson(row, null));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<IQueryable<JobApplication>> ScopedApplicationsAsync(Guid? company, Guid? posting, string? status, bool? review, CancellationToken ct, params string[] rights)
    {
        var rows = db.Set<JobApplication>().AsNoTracking();
        if (company is { } c)
        {
            rows = rows.Where(a => a.CompanyId == c);
        }

        if (posting is { } p)
        {
            rows = rows.Where(a => a.PostingId == p);
        }

        if (!string.IsNullOrEmpty(status))
        {
            rows = rows.Where(a => a.Status == status);
        }

        if (review is true)
        {
            rows = rows.Where(a => a.ReviewNeeded && a.ReviewedAt == null && a.Status == RecruitmentCodes.Active);
        }

        rows = await scope.ApplyAsync(rows, ApplicationAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        foreach (var right in rights) // for these applications, not in any company (S1.84c, R-2600)
        {
            rows = await scope.ApplyActionAsync(rows, ApplicationAccess.Scope, right, Source, ct).ConfigureAwait(false);
        }

        return rows;
    }

    /// <summary>
    /// Field access of each application's candidate data (review S1.66 M3, R-611): only the roles granting the read whose data scope covers that application count,
    /// never one map merged across roles and companies.
    /// </summary>
    private async Task<IReadOnlyList<FieldAccessMap>> MapsAsync(FieldCatalog catalog, IReadOnlyList<JobApplication> applications, CancellationToken ct)
    {
        var plan = await fields.PlanAsync(catalog, ApplicationAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        return await plan.ResolveAsync(applications, Source, ct).ConfigureAwait(false);
    }

    /// <summary>A candidate's field access: the most open of the maps of their applications in the caller's view (each decided by the roles covering it).</summary>
    private async Task<Dictionary<Guid, FieldAccessMap>> CandidateMapsAsync(IReadOnlyList<JobApplication> inView, CancellationToken ct)
    {
        var maps = await MapsAsync(CandidateAccess.Fields, inView, ct).ConfigureAwait(false);
        return inView.Select((a, i) => (a.CandidateId, Map: maps[i])).GroupBy(x => x.CandidateId)
            .ToDictionary(g => g.Key, g => FieldAccessMap.Merge([.. g.Select(x => x.Map)]));
    }

    private async Task LogAsync(FieldCatalog catalog, List<JsonObject> shaped, IReadOnlyList<FieldAccessMap> access, Guid? entity, CancellationToken ct)
    {
        var shown = FieldShaping.SensitiveShown(shaped, catalog, access); // one access map per row
        if (shown.Count > 0)
        {
            await accessLog.RecordAsync(catalog.Resource, entity, shown, "view", shaped.Count, ct).ConfigureAwait(false);
        }
    }

    private static string Escape(string term) => term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    private static JsonObject CandidateJson(Candidate c) => new()
    {
        ["id"] = c.Id,
        ["firstName"] = c.FirstName,
        ["lastName"] = c.LastName,
        ["email"] = c.Email,
        ["phone"] = c.Phone,
        ["city"] = c.City,
        ["nationalIdKind"] = c.NationalIdKind,
        ["nationalIdLast4"] = c.NationalIdLast4,
        ["profile"] = c.Profile is null ? null : JsonNode.Parse(c.Profile.RootElement.GetRawText()),
        ["source"] = c.Source,
        ["lastAppliedAt"] = c.LastAppliedAt,
        ["anonymisedAt"] = c.AnonymisedAt,
        ["rowVersion"] = c.RowVersion,
    };

    private static JsonObject ApplicationJson(JobApplication a, string? postingTitle) => new()
    {
        ["id"] = a.Id,
        ["companyId"] = a.CompanyId,
        ["candidateId"] = a.CandidateId,
        ["postingId"] = a.PostingId,
        ["postingTitle"] = postingTitle,
        ["requisitionId"] = a.RequisitionId,
        ["source"] = a.Source,
        ["submittedAt"] = a.SubmittedAt,
        ["status"] = a.Status,
        ["reviewNeeded"] = a.ReviewNeeded && a.ReviewedAt == null,
        ["knockout"] = a.Knockout is null ? null : JsonNode.Parse(a.Knockout.RootElement.GetRawText()),
        ["reviewedAt"] = a.ReviewedAt,
        ["dispositionReason"] = a.DispositionReason,
        ["withdrawnAt"] = a.WithdrawnAt,
        ["rowVersion"] = a.RowVersion,
    };
}
