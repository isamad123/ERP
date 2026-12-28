using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>
/// The knowledge base (slice S1.72c item 15; FR-HRM-ERL-05, -07): articles with versions and a language per text, an audience rule of the S1.23 language, search by keyword and
/// helpful votes. A reader sees only the published version and only if the audience rule names them; writers (<c>hrm.kb.manage</c>) see everything. A published text never
/// changes: a correction is the next version (ruling R-1454). Body text passes the allow-list sanitiser of the recruitment module before it is stored.
/// </summary>
internal sealed class KnowledgeBaseService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    EmploymentApplier applier,
    IOrgStructure org) : IKnowledgeBaseService
{
    public const string CodeInvalid = "errors.hrm.kb.code_invalid";
    public const string TextInvalid = "errors.hrm.kb.text_invalid";
    public const string LanguageInvalid = "errors.hrm.kb.language_invalid";
    public const string AudienceInvalid = "errors.hrm.kb.audience_invalid";
    public const string CodeTaken = "errors.hrm.kb.code_taken";
    public const string NotDraftable = "errors.hrm.kb.not_draftable";
    public const string AlreadyVoted = "errors.hrm.kb.already_voted";
    public const string NothingToPublish = "errors.hrm.kb.nothing_to_publish";

    private static readonly string[] Languages = ["en", "ur"];
    private static readonly string[] Current = ["active", "on_notice"];

    private DateTimeOffset Now() => new(clock.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);

    private static PeopleResult Done(object body) => new(PeopleOutcome.Done, Body: body);

    private async Task<bool> ManagerAsync(CancellationToken ct) => await permissions.HasPermissionAsync(HelpdeskPermissions.KbManage, ct).ConfigureAwait(false);

    /// <summary>Whether the caller writes the articles of this company: a right given for another company does not count here (S1.84c, R-2600).</summary>
    private async Task<bool> ManagerOfAsync(Guid company, CancellationToken ct) => await caller.CoversCompanyAsync(HelpdeskPermissions.KbManage, company, ct).ConfigureAwait(false);

    private async Task<bool> ReaderAsync(CancellationToken ct) => await permissions.HasPermissionAsync(HelpdeskPermissions.KbRead, ct).ConfigureAwait(false);

    private async Task<Employment?> OwnAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).OrderBy(e => e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private async Task<bool> MayReadAsync(KbArticleVersion v, Employment? person, bool manager, CancellationToken ct)
    {
        if (manager)
        {
            return true;
        }

        if (person is null)
        {
            return false;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, await applier.ZoneAsync(person.CompanyId, ct).ConfigureAwait(false)).DateTime);
        return await HelpdeskAudience.MeetsAsync(db, org, person.Id, v.AudienceRule.RootElement, today, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ListAsync(Guid? companyId, string? search, bool manage, CancellationToken cancellationToken)
    {
        var manager = manage && await ManagerAsync(cancellationToken).ConfigureAwait(false);
        if (!manager && !await ReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var person = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var company = manager ? companyId ?? person?.CompanyId : person?.CompanyId;
        if (company is not { } of)
        {
            return PeopleResult.NotFound;
        }

        if (manager && !await ManagerOfAsync(of, cancellationToken).ConfigureAwait(false))
        {
            return Done(Array.Empty<object>());
        }

        var articles = await db.Set<KbArticle>().AsNoTracking().Where(a => a.CompanyId == company && (manager || a.Status == "published")).OrderBy(a => a.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<object>();
        var words = KbMatch.Words(search);
        foreach (var a in articles)
        {
            var version = manager
                ? await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == a.Id).OrderByDescending(v => v.VersionNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                : a.CurrentVersionId is { } cv ? await db.Set<KbArticleVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == cv, cancellationToken).ConfigureAwait(false) : null;
            if (version is null || !await MayReadAsync(version, person, manager, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var rows = await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == a.Id && v.VersionNo == version.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (words.Count > 0 && KbMatch.Suggest(search!, [new KbMatch.Candidate(a.Code, string.Join(' ', rows.Select(r => r.Title)), string.Join(' ', rows.Select(r => r.Keywords)), a.HelpfulYes)], 1).Count == 0)
            {
                continue;
            }

            result.Add(new { a.Id, a.Code, a.Status, version.VersionNo, Titles = rows.ToDictionary(r => r.Language, r => r.Title), a.HelpfulYes, a.HelpfulNo, a.RowVersion });
        }

        return Done(result);
    }

    public async Task<PeopleResult> GetAsync(string code, string? language, Guid? companyId, CancellationToken cancellationToken)
    {
        var manager = await ManagerAsync(cancellationToken).ConfigureAwait(false);
        if (!manager && !await ReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var person = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var own = person?.CompanyId;
        var company = companyId ?? own; // a named company is looked into whatever one's own is; only its writers find anything there (R-2928)
        var named = await db.Set<KbArticle>().AsNoTracking().Where(a => a.Code == code && (company == null || a.CompanyId == company)).OrderBy(a => a.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        KbArticle? article = null;
        var writes = false;
        foreach (var a in named)
        {
            writes = manager && await ManagerOfAsync(a.CompanyId, cancellationToken).ConfigureAwait(false);
            if (writes || (a.CompanyId == own && a.Status == "published"))
            {
                article = a;
                break;
            }
        }

        manager = writes;
        if (article is null)
        {
            return PeopleResult.NotFound;
        }

        var version = manager
            ? await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == article.Id).OrderByDescending(v => v.VersionNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            : article.CurrentVersionId is { } cv ? await db.Set<KbArticleVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == cv, cancellationToken).ConfigureAwait(false) : null;
        if (version is null || !await MayReadAsync(version, person, manager, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == article.Id && v.VersionNo == version.VersionNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        var pick = rows.FirstOrDefault(r => r.Language == language) ?? rows.FirstOrDefault(r => r.Language == "en") ?? rows[0];
        return Done(new
        {
            article.Id, article.Code, article.Status, pick.VersionNo, pick.Language, pick.Title, pick.Body, Languages = rows.Select(r => r.Language).ToList(),
            AudienceRule = manager ? (JsonElement?)pick.AudienceRule.RootElement.Clone() : null, pick.Keywords, article.HelpfulYes, article.HelpfulNo, article.RowVersion,
        });
    }

    private static PeopleResult? Check(ArticleWrite write, out string title, out string body)
    {
        title = write.Title?.Trim() ?? string.Empty;
        body = RichText.Sanitize(write.Body);
        if (title.Length is 0 or > 200 || RichText.PlainText(body).Length is 0 || body.Length > 100_000)
        {
            return PeopleResult.Invalid(TextInvalid);
        }

        if (write.Language is null || !Languages.Contains(write.Language))
        {
            return PeopleResult.Invalid(LanguageInvalid);
        }

        if (write.AudienceRule is { } rule && !(rule.ValueKind == JsonValueKind.Object && (!rule.EnumerateObject().Any() || PublicationRules.ParseRule(rule).Rule is not null)))
        {
            return PeopleResult.Invalid(AudienceInvalid);
        }

        return write.Keywords?.Length > 500 ? PeopleResult.Invalid(TextInvalid) : null;
    }

    private static KbArticleVersion Row(KbArticle a, int versionNo, string language, string title, string body, JsonElement? rule, string? keywords, DateTimeOffset now, Guid by) => new()
    {
        Id = Guid.CreateVersion7(now), CompanyId = a.CompanyId, ArticleId = a.Id, VersionNo = versionNo, Language = language, Title = title, Body = body,
        AudienceRule = rule is { } r ? JsonSerializer.SerializeToDocument(r) : JsonDocument.Parse("{}"), Keywords = string.IsNullOrWhiteSpace(keywords) ? null : keywords.Trim(),
        CreatedAt = now, CreatedBy = by,
    };

    public async Task<PeopleResult> CreateAsync(ArticleWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await ManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var code = write.Code?.Trim();
        if (code is not { Length: > 0 and <= 60 } || !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') || write.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!await ManagerOfAsync(company, cancellationToken).ConfigureAwait(false) || !await CaseTypeService.CompanyExistsAsync(db, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (Check(write, out var title, out var body) is { } refusal)
        {
            return refusal;
        }

        if (await db.Set<KbArticle>().AnyAsync(a => a.CompanyId == company && a.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var now = Now();
        var article = new KbArticle
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = code, Status = "draft", HelpfulYes = 0, HelpfulNo = 0,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(article);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // the version's foreign key needs the article saved first
        db.Add(Row(article, 1, write.Language!, title, body, write.AudienceRule, write.Keywords, now, actor.UserId));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { article.Id, article.Code, VersionNo = 1 });
    }

    public async Task<PeopleResult> NewVersionAsync(Guid id, ArticleWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await ManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var article = await db.Set<KbArticle>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (article is null || !await ManagerOfAsync(article.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (Check(write, out var title, out var body) is { } refusal)
        {
            return refusal;
        }

        var all = await db.Set<KbArticleVersion>().AsNoTracking().Where(v => v.ArticleId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var latest = all.Max(v => v.VersionNo);
        var now = Now();
        var next = latest + 1;
        // The other languages carry over unchanged into the new version; the language written replaces its own text.
        foreach (var carry in all.Where(v => v.VersionNo == latest && v.Language != write.Language))
        {
            db.Add(Row(article, next, carry.Language, carry.Title, carry.Body, carry.AudienceRule.RootElement, carry.Keywords, now, actor.UserId));
        }

        var previous = all.FirstOrDefault(v => v.VersionNo == latest && v.Language == write.Language);
        db.Add(Row(article, next, write.Language!, title, body, write.AudienceRule ?? previous?.AudienceRule.RootElement, write.Keywords ?? previous?.Keywords, now, actor.UserId));
        // A published article stays published: its readers keep the version current_version_id names until the new one is published.
        EmploymentApplier.Bump(article, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { article.Id, VersionNo = next });
    }

    public async Task<PeopleResult> PublishAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await ManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var article = await db.Set<KbArticle>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (article is null || !await ManagerOfAsync(article.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var latest = await db.Set<KbArticleVersion>().Where(v => v.ArticleId == id).OrderByDescending(v => v.VersionNo).ThenBy(v => v.Language).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (latest.Count == 0)
        {
            return PeopleResult.Conflict(NothingToPublish);
        }

        var versionNo = latest[0].VersionNo;
        var now = Now();
        article.Status = "published";
        article.CurrentVersionId = latest.First(v => v.VersionNo == versionNo).Id;
        EmploymentApplier.Bump(article, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { article.Id, article.Status, VersionNo = versionNo });
    }

    public async Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await ManagerAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var article = await db.Set<KbArticle>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (article is null || !await ManagerOfAsync(article.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        article.Status = "retired";
        EmploymentApplier.Bump(article, Now(), actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }

    public async Task<PeopleResult> VoteAsync(string code, bool helpful, CancellationToken cancellationToken)
    {
        if (!await ReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var person = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var article = person is null ? null : await db.Set<KbArticle>().FirstOrDefaultAsync(a => a.CompanyId == person.CompanyId && a.Code == code && a.Status == "published", cancellationToken).ConfigureAwait(false);
        if (article is null)
        {
            return PeopleResult.NotFound;
        }

        var version = article.CurrentVersionId is { } cv ? await db.Set<KbArticleVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == cv, cancellationToken).ConfigureAwait(false) : null;
        if (version is null || !await MayReadAsync(version, person, false, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await db.Set<KbVote>().AnyAsync(v => v.ArticleId == article.Id && v.UserId == actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyVoted);
        }

        var now = Now();
        db.Add(new KbVote { Id = Guid.CreateVersion7(now), CompanyId = article.CompanyId, ArticleId = article.Id, UserId = actor.UserId, Helpful = helpful, VotedAt = now, CreatedAt = now, CreatedBy = actor.UserId });
        if (helpful)
        {
            article.HelpfulYes++;
        }
        else
        {
            article.HelpfulNo++;
        }

        EmploymentApplier.Bump(article, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { article.Code, article.HelpfulYes, article.HelpfulNo });
    }
}
