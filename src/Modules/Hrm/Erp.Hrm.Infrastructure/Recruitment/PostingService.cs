using System.Security.Cryptography;
using System.Text.Json;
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
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Job postings and screening questions (slice S1.66 Build item 2; FR-HRM-REC-02, REC-05). A posting belongs to an approved or open requisition (database rule
/// <c>hrm.tg_job_postings_rules</c>), takes the requisition's unit and company, starts from a template of the option list <c>hrm.posting_templates</c> when no text is
/// given, and keeps a random 128-bit public id, the only id the careers page accepts. Its description is sanitised on every write (<see cref="RichText"/>, R-695).
/// It is edited and its questions replaced while it is a draft; once published only its closing date changes; it goes back to draft only while nobody applied;
/// closing is final. Publishing the first posting of an approved requisition opens the requisition. Custom fields are checked by the kernel validator (S1.15b).
/// A knockout rule never rejects: it puts the application in the recruiter's review queue with its reason (R-699).
/// </summary>
internal sealed class PostingService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ICustomFieldValidator customFields,
    IOptionListReader options,
    IOrgStructure org,
    EmploymentApplier applier) : IPostingService
{
    public const string TemplateList = "hrm.posting_templates";
    private const int TitleLength = 200;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(PostingQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = db.Set<JobPosting>().AsNoTracking();
        if (query.CompanyId is { } company)
        {
            rows = rows.Where(p => p.CompanyId == company);
        }

        if (query.RequisitionId is { } requisition)
        {
            rows = rows.Where(p => p.RequisitionId == requisition);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            rows = rows.Where(p => p.Status == query.Status);
        }

        rows = await ReadableAsync(rows, cancellationToken).ConfigureAwait(false);
        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await rows.OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = items.Select(p => p.Id).ToList();
        var zones = await RecruitmentSupport.ZonesAsync(applier, items.Select(p => p.CompanyId), cancellationToken).ConfigureAwait(false);
        var counts = await db.Set<JobApplication>().AsNoTracking().Where(a => ids.Contains(a.PostingId)).GroupBy(a => a.PostingId)
            .Select(g => new { g.Key, Count = g.Count(), Review = g.Count(a => a.ReviewNeeded && a.ReviewedAt == null && a.Status == RecruitmentCodes.Active) })
            .ToDictionaryAsync(x => x.Key, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total, page, pageSize = size,
            items = items.Select(p => new
            {
                id = p.Id, companyId = p.CompanyId, requisitionId = p.RequisitionId, publicId = p.PublicId, title = p.Title, status = p.Status, language = p.Language,
                opensAt = p.OpensAt, closesAt = p.ClosesAt, closesOn = RecruitmentDays.Of(p.ClosesAt, zones[p.CompanyId]), publishedAt = p.PublishedAt, rowVersion = p.RowVersion,
                audience = PostingAudience.Of(p.InternalOnly, p.PublicFrom), publicOn = RecruitmentDays.Of(p.PublicFrom, zones[p.CompanyId]),
                applications = counts.TryGetValue(p.Id, out var c) ? c.Count : 0, toReview = counts.TryGetValue(p.Id, out var r) ? r.Review : 0,
            }),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await (await ReadableAsync(db.Set<JobPosting>().AsNoTracking(), cancellationToken).ConfigureAwait(false)).FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// The postings the caller reads: those inside the reach of the right, and those of the requisitions they are the hiring manager of. A posting names no person, so a reach of "one's own" or
    /// "the direct team" alone fitted none and the hiring manager was told that there were none (G1, R-3463).
    /// </summary>
    private async Task<IQueryable<JobPosting>> ReadableAsync(IQueryable<JobPosting> rows, CancellationToken ct)
    {
        var reached = await scope.ApplyAsync(db.Set<JobPosting>().AsNoTracking(), JobPostingAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var me = actor.UserId;
        var own = db.Set<Requisition>().Where(r => db.Set<Employment>().Any(e => e.Id == r.HiringManagerEmploymentId && e.UserRef == me));
        return rows.Where(p => reached.Any(x => x.Id == p.Id) || own.Any(r => r.Id == p.RequisitionId));
    }

    public async Task<PeopleResult> CreateAsync(PostingWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.RequisitionId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["requisitionId"] = [RecruitmentErrors.Required] });
        }

        var requisition = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == write.RequisitionId, cancellationToken).ConfigureAwait(false);
        if (requisition is null || !await scope.AllowsActionAsync(requisition, RequisitionAccess.Scope, RecruitmentPermissions.PostingsManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["requisitionId"] = [RecruitmentErrors.NotInCompany] });
        }

        if (requisition.Status is not (RecruitmentCodes.Approved or RecruitmentCodes.Open))
        {
            return PeopleResult.Conflict(RecruitmentErrors.RequisitionNotApproved);
        }

        var now = clock.UtcNow;
        var language = write.Language ?? "en";
        var description = write.Description;
        if (string.IsNullOrWhiteSpace(description) && !string.IsNullOrEmpty(write.TemplateCode))
        {
            var template = (await options.ItemsAsync(TemplateList, activeOnly: true, cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Code == write.TemplateCode);
            if (template is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["templateCode"] = [RecruitmentErrors.Invalid] });
            }

            var key = language == "ur" ? "descriptionUr" : "descriptionEn";
            description = template.Attributes.ValueKind == JsonValueKind.Object && template.Attributes.TryGetProperty(key, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
        }

        var row = new JobPosting
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = requisition.CompanyId,
            RequisitionId = requisition.Id,
            PublicId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            OrgUnitId = requisition.OrgUnitId,
            LocationId = requisition.LocationId,
            EmploymentType = requisition.EmploymentType,
            Title = requisition.JobTitle,
            Description = string.Empty,
            Language = "en",
            Status = RecruitmentCodes.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        var problem = await ApplyAsync(row, write with { Description = description, Language = language }, creating: true, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (!await scope.AllowsAsync(row, JobPostingAccess.Scope, "manage", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        await using var custom = await CustomAsync(row.CompanyId, null, write.Custom, null, update: false, cancellationToken).ConfigureAwait(false);
        if (custom.Refusal is not null)
        {
            return custom.Refusal;
        }

        row.Custom = custom.Check!.Values;
        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, PostingWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, write.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            var zone = await applier.ZoneAsync(row!.CompanyId, cancellationToken).ConfigureAwait(false);
            var closesOn = write.ClosesOn is { } last ? RecruitmentDays.End(last, zone) : (DateTimeOffset?)null;
            if (row.Status == RecruitmentCodes.Published)
            {
                // Once people can apply, only the closing date moves (what they applied to stays as it was) and, while a job is still for own people only, the day it goes on the careers page.
                if (write.Title is not null || write.Description is not null || write.LocationId is not null || write.EmploymentType is not null || write.Language is not null
                    || write.OpensAt is not null || write.Custom is not null || (write.ClosesAt ?? closesOn) is null && write.Audience is null && write.PublicOn is null)
                {
                    return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
                }

                var closes = write.ClosesAt ?? closesOn ?? row.ClosesAt;
                if (closes <= (row.OpensAt ?? row.PublishedAt))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["closesAt"] = [RecruitmentErrors.ClosesBeforeOpens] });
                }

                if (Audience(row, write, closes, zone, clock.UtcNow, published: true) is { } refusedAudience)
                {
                    return refusedAudience;
                }

                row.ClosesAt = closes;
            }
            else if (row.Status == RecruitmentCodes.Draft)
            {
                var problem = await ApplyAsync(row, write, creating: false, cancellationToken).ConfigureAwait(false);
                if (problem is not null)
                {
                    return problem;
                }

                if (write.Custom is not null)
                {
                    await using var custom = await CustomAsync(row.CompanyId, row.Id, write.Custom, row.Custom, update: true, cancellationToken).ConfigureAwait(false);
                    if (custom.Refusal is not null)
                    {
                        return custom.Refusal;
                    }

                    row.Custom = custom.Check!.Values;
                    EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
                }
            }
            else
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
            }

            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SetQuestionsAsync(Guid id, QuestionsWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var given = write.Questions ?? [];
        if (given.Count > RecruitmentRules.MaxQuestions)
        {
            return PeopleResult.Invalid(RecruitmentErrors.TooManyQuestions);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        for (var i = 0; i < given.Count; i++)
        {
            var q = given[i];
            var choices = (q.Options ?? []).Select(o => o.Code ?? string.Empty).ToList();
            var problems = RecruitmentRules.CheckQuestion(q.Kind, q.Text, choices, q.Knockout).ToList();
            if (q.Kind == "choice" && (q.Options ?? []).Any(o => o.Label is null || !o.Label.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || o.Label.Any(l => l.Key is not ("en" or "ur") || l.Value.Length > 200)))
            {
                problems.Add("options");
            }

            foreach (var field in problems.Distinct(StringComparer.Ordinal))
            {
                errors[$"questions[{i}].{field}"] = [RecruitmentErrors.QuestionInvalid];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, write.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Draft)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
            }

            // A draft has no application (an application needs a published posting), so its questions are replaced as a set.
            var now = clock.UtcNow;
            await db.Set<PostingQuestion>().Where(q => q.PostingId == row.Id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < given.Count; i++)
            {
                var q = given[i];
                db.Add(new PostingQuestion
                {
                    Id = Guid.CreateVersion7(now),
                    PostingId = row.Id,
                    SortOrder = i + 1,
                    Kind = q.Kind!,
                    Required = q.Required ?? false,
                    TextI18n = JsonDocument.Parse(q.Text!.Value.GetRawText()),
                    Options = q.Kind == "choice" ? RecruitmentSupport.Doc((q.Options ?? []).Select(o => new { code = o.Code, label = o.Label })) : null,
                    Knockout = q.Knockout is { ValueKind: JsonValueKind.Object } k ? JsonDocument.Parse(k.GetRawText()) : null,
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                });
            }

            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PublishAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Draft)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotDraft);
            }

            if (string.IsNullOrWhiteSpace(RichText.PlainText(row.Description)))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["description"] = [RecruitmentErrors.Required] });
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.requisitions where id = {row.RequisitionId} for update", cancellationToken).ConfigureAwait(false);
            var requisition = await db.Set<Requisition>().FirstAsync(r => r.Id == row.RequisitionId, cancellationToken).ConfigureAwait(false);
            if (requisition.Status is not (RecruitmentCodes.Approved or RecruitmentCodes.Open))
            {
                return PeopleResult.Conflict(RecruitmentErrors.RequisitionNotApproved);
            }

            var now = clock.UtcNow;
            if (requisition.Status == RecruitmentCodes.Approved)
            {
                requisition.Status = RecruitmentCodes.Open;
                EmploymentApplier.Bump(requisition, now, actor.UserId);
            }

            row.Status = RecruitmentCodes.Published;
            row.PublishedAt = now;
            row.PublishedBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UnpublishAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status != RecruitmentCodes.Published)
            {
                return PeopleResult.Conflict(RecruitmentErrors.NotPublished);
            }

            if (await db.Set<JobApplication>().AnyAsync(a => a.PostingId == row.Id, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(RecruitmentErrors.HasApplications);
            }

            row.Status = RecruitmentCodes.Draft;
            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CloseAsync(Guid id, RecruitmentAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PostingsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (row, refused) = await LockedAsync(id, action.RowVersion, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (row!.Status == RecruitmentCodes.Closed)
            {
                return PeopleResult.Conflict(RecruitmentErrors.BadStatus);
            }

            var now = clock.UtcNow;
            row.Status = RecruitmentCodes.Closed;
            row.ClosedAt = now;
            row.ClosedBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(row, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(JobPosting? Row, PeopleResult? Refusal)> LockedAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.job_postings where id = {id} for update", ct).ConfigureAwait(false);
        var row = await db.Set<JobPosting>().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, JobPostingAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        // Until when and among whom a job is open is not for somebody who applied for it (R-3959).
        if (await OwnApplications.RefusalAsync(db, row.Id, actor.UserId, ct).ConfigureAwait(false) is { } applied)
        {
            return (null, applied);
        }

        return row.RowVersion != rowVersion ? (null, PeopleResult.Conflict(PersonServiceKeys.Concurrency)) : (row, null);
    }

    private async Task<PeopleResult?> ApplyAsync(JobPosting row, PostingWrite write, bool creating, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var title = write.Title?.Trim() ?? row.Title;
        if (string.IsNullOrEmpty(title) || title.Length > TitleLength)
        {
            errors["title"] = [string.IsNullOrEmpty(title) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong];
        }

        var description = write.Description is null ? row.Description : RichText.Sanitize(write.Description);
        if (description.Length > RichText.MaxLength + 2000)
        {
            errors["description"] = [RecruitmentErrors.TooLong];
        }

        var language = write.Language ?? row.Language;
        if (language is not ("en" or "ur"))
        {
            errors["language"] = [RecruitmentErrors.Invalid];
        }

        var type = write.EmploymentType?.Trim() ?? row.EmploymentType;
        if (type is { Length: > 40 })
        {
            errors["employmentType"] = [RecruitmentErrors.TooLong];
        }

        var opens = write.OpensAt ?? row.OpensAt;
        var zone = await applier.ZoneAsync(row.CompanyId, ct).ConfigureAwait(false);
        var closes = write.ClosesAt ?? (write.ClosesOn is { } last ? RecruitmentDays.End(last, zone) : row.ClosesAt);
        if (opens is not null && closes is not null && closes <= opens)
        {
            errors["closesAt"] = [RecruitmentErrors.ClosesBeforeOpens];
        }

        if (write.TemplateCode is { Length: > 40 })
        {
            errors["templateCode"] = [RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (write.LocationId is { } l && ((await org.FindAsync(OrgRecordKind.Location, [l], ct).ConfigureAwait(false)) is not [{ IsActive: true } location] || location.CompanyId != row.CompanyId))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["locationId"] = [RecruitmentErrors.NotInCompany] });
        }

        if (Audience(row, write, closes, zone, clock.UtcNow, published: false) is { } refused)
        {
            return refused;
        }

        row.Title = title;
        row.Description = description;
        row.Language = language;
        row.EmploymentType = string.IsNullOrEmpty(type) ? null : type;
        row.LocationId = write.LocationId ?? row.LocationId;
        row.OpensAt = opens;
        row.ClosesAt = closes;
        row.TemplateCode = creating ? write.TemplateCode : write.TemplateCode ?? row.TemplateCode;
        return null;
    }

    /// <summary>
    /// For whom the job is (R-3530): written on a draft; on a published job only the day it goes on the careers page changes, and only while it has not come. A job is never taken back from the
    /// public. Null when nothing is wrong; the row then holds what was asked for.
    /// </summary>
    private static PeopleResult? Audience(JobPosting row, PostingWrite write, DateTimeOffset? closes, TimeZoneInfo zone, DateTimeOffset now, bool published)
    {
        if (write.Audience is null && write.PublicOn is null)
        {
            // A closing day moved before the public day would leave the careers page without the job it was promised.
            return row.PublicFrom is { } kept && closes <= kept ? PeopleResult.Fields(new Dictionary<string, string[]> { ["closesAt"] = [RecruitmentErrors.PublicAfterClosing] }) : null;
        }

        var audience = write.Audience ?? (row.InternalOnly ? PostingAudience.OwnPeopleFirst : PostingAudience.Everybody);
        if (!PostingAudience.All.Contains(audience, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["audience"] = [RecruitmentErrors.Invalid] });
        }

        if (published && (PostingAudience.IsPublic(row.InternalOnly, row.PublicFrom, now) || audience == PostingAudience.Everybody))
        {
            return audience == PostingAudience.Of(row.InternalOnly, row.PublicFrom) && write.PublicOn is null ? null : PeopleResult.Conflict(RecruitmentErrors.AudienceFixed);
        }

        DateTimeOffset? from = null;
        if (audience == PostingAudience.OwnPeopleFirst)
        {
            from = write.PublicOn is { } day ? RecruitmentDays.Start(day, zone) : row.PublicFrom;
            if (from is null || (write.PublicOn is { } asked && asked < RecruitmentDays.Of(now, zone)))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["publicOn"] = [from is null ? RecruitmentErrors.Required : RecruitmentErrors.PublicInPast] });
            }

            if (closes <= from)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["publicOn"] = [RecruitmentErrors.PublicAfterClosing] });
            }
        }

        row.InternalOnly = audience != PostingAudience.Everybody;
        row.PublicFrom = from;
        return null;
    }

    private async Task<CustomOutcome> CustomAsync(Guid company, Guid? rowId, JsonElement? requested, JsonDocument? stored, bool update, CancellationToken ct)
    {
        // The right to write a posting is "manage"; no role holds an "update" or "create" of postings, so asking for those closed every custom field (G1, R-3463).
        var access = await fields.ForAsync(JobPostingAccess.Fields, "manage", company, ct).ConfigureAwait(false);
        var denied = new List<string>();
        var merged = FieldShaping.MergeCustom(requested, stored, access, denied);
        if (denied.Count > 0)
        {
            return new(null, new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable,
                FieldErrors: denied.Distinct(StringComparer.Ordinal).ToDictionary(f => f, _ => new[] { FieldShaping.NotEditable }, StringComparer.Ordinal)));
        }

        var check = await customFields.CheckAsync(new CustomWrite("hrm.job_postings", rowId, company, merged, stored, key => access.CanEdit(FieldAccessMap.CustomPrefix + key), update), ct).ConfigureAwait(false);
        if (check.Errors.Count > 0)
        {
            var refusal = PeopleResult.Fields(check.Errors.ToDictionary(e => e.Key, e => new[] { e.Value }, StringComparer.Ordinal));
            await check.DisposeAsync().ConfigureAwait(false);
            return new(null, refusal);
        }

        return new(check, null);
    }

    private sealed class CustomOutcome(CustomCheck? check, PeopleResult? refusal) : IAsyncDisposable
    {
        public CustomCheck? Check { get; } = check;

        public PeopleResult? Refusal { get; } = refusal;

        public ValueTask DisposeAsync() => Check?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private static PeopleResult? Refusal(Npgsql.PostgresException pg) => pg.ConstraintName switch
    {
        "ck_job_postings_rules" => PeopleResult.Conflict(RecruitmentErrors.BadStatus),
        "ck_requisitions_rules" => PeopleResult.Conflict(RecruitmentErrors.BadStatus),
        _ => null,
    };

    private async Task<object> BodyAsync(JobPosting p, CancellationToken ct)
    {
        var questions = await db.Set<PostingQuestion>().AsNoTracking().Where(q => q.PostingId == p.Id).OrderBy(q => q.SortOrder).ToListAsync(ct).ConfigureAwait(false);
        var applications = await db.Set<JobApplication>().AsNoTracking().CountAsync(a => a.PostingId == p.Id, ct).ConfigureAwait(false);
        var zone = await applier.ZoneAsync(p.CompanyId, ct).ConfigureAwait(false);
        return new
        {
            id = p.Id,
            companyId = p.CompanyId,
            requisitionId = p.RequisitionId,
            publicId = p.PublicId,
            title = p.Title,
            description = p.Description,
            orgUnitId = p.OrgUnitId,
            locationId = p.LocationId,
            employmentType = p.EmploymentType,
            templateCode = p.TemplateCode,
            language = p.Language,
            opensAt = p.OpensAt,
            closesAt = p.ClosesAt,
            closesOn = RecruitmentDays.Of(p.ClosesAt, zone),
            internalOnly = p.InternalOnly,
            audience = PostingAudience.Of(p.InternalOnly, p.PublicFrom),
            publicOn = RecruitmentDays.Of(p.PublicFrom, zone),
            isPublic = PostingAudience.IsPublic(p.InternalOnly, p.PublicFrom, clock.UtcNow),
            publishedAt = p.PublishedAt,
            closedAt = p.ClosedAt,
            status = p.Status,
            custom = p.Custom.RootElement,
            rowVersion = p.RowVersion,
            applications,
            questions = questions.Select(q => new
            {
                id = q.Id, sortOrder = q.SortOrder, kind = q.Kind, required = q.Required, text = q.TextI18n.RootElement, options = q.Options?.RootElement, knockout = q.Knockout?.RootElement,
            }),
        };
    }
}
