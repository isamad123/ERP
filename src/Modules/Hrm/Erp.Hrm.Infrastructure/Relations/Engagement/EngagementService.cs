using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

/// <summary>
/// Announcements with acknowledgement tracking, polls, surveys and the directory (slice S1.72c instalment 2; FR-HRM-ERL-06, -07, NTF-13). Audiences are the S1.23 rule language
/// over the company's current employments. <b>Anonymity (R-1550, R-1552):</b> a survey answer sheet and an anonymous vote hold the answers and the segment codes of the person
/// and nothing else: no person, no user, no token, no time of day; who has answered lives in <c>survey_invites</c> and <c>poll_receipts</c>, which hold no answer and no key to one.
/// Results show only from the minimum group (<see cref="EngagementRules"/>). Notices carry a link and never a title or a question (R-1553).
/// </summary>
internal sealed partial class EngagementService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ISettings settings,
    EmploymentApplier applier,
    IOrgStructure org,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider keys) : IEngagementService
{
    public const string Stale = "errors.data.concurrency";
    public const string TitleInvalid = "errors.hrm.engagement.title_invalid";
    public const string BodyInvalid = "errors.hrm.engagement.body_invalid";
    public const string AudienceInvalid = "errors.hrm.engagement.audience_invalid";
    public const string ScheduleInvalid = "errors.hrm.engagement.schedule_invalid";
    public const string NotDraft = "errors.hrm.engagement.not_draft";
    public const string NotPublished = "errors.hrm.engagement.not_published";
    public const string Expired = "errors.hrm.engagement.expired";
    public const string EmploymentRequired = "errors.hrm.engagement.employment_required";
    public const string OptionsInvalid = "errors.hrm.engagement.options_invalid";
    public const string ChoiceInvalid = "errors.hrm.engagement.choice_invalid";
    public const string NotOpen = "errors.hrm.engagement.not_open";
    public const string NotAsked = "errors.hrm.engagement.not_asked";
    public const string AlreadyAnswered = "errors.hrm.engagement.already_answered";
    public const string QuestionsInvalid = "errors.hrm.engagement.questions_invalid";
    public const string AnswersInvalid = "errors.hrm.engagement.answers_invalid";
    public const string NamedSurvey = "errors.hrm.engagement.named_survey_not_built";
    public const string ByInvalid = "errors.hrm.engagement.by_invalid";
    public const string NotClosed = "errors.hrm.engagement.not_closed";
    public const string NobodyAsked = "errors.hrm.engagement.nobody_asked";

    private static readonly string[] Current = EngagementSupport.Current;

    private DbContextScopeSource Source => new(db);

    private async Task<IQueryable<T>> InScopeAsync<T>(IQueryable<T> query, ScopeTarget<T> target, string action, CancellationToken ct)
        where T : class => await scope.ApplyAsync(query, target, action, Source, ct).ConfigureAwait(false);

    private async Task<bool> AllowedAsync<T>(T row, ScopeTarget<T> target, string action, CancellationToken ct)
        where T : class => await scope.AllowsAsync(row, target, action, Source, ct).ConfigureAwait(false);

    private DateTimeOffset Now() => new(clock.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);

    private async Task<bool> MayAsync(string permission, CancellationToken ct) => await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);

    private async Task<Employment?> OwnEmploymentAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).OrderBy(e => e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <summary>The company a manager works on (the one asked for, else their own employment's), refusing one that does not exist.</summary>
    private async Task<Guid?> CompanyAsync(Guid? asked, CancellationToken ct)
    {
        var company = asked ?? (await OwnEmploymentAsync(ct).ConfigureAwait(false))?.CompanyId;
        return company is { } c && await CaseTypeService.CompanyExistsAsync(db, c, ct).ConfigureAwait(false) ? c : null;
    }

    private async Task<DateOnly> TodayAsync(Guid company, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now(), zone).DateTime);
    }

    private async Task<int> MinGroupAsync(CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmErlSurveyMinGroup, SettingContext.Customer, ct).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : 0;

    private static PeopleResult Done(object body) => new(PeopleOutcome.Done, Body: body);

    private static string? Clean(string? text, int max) => text is null ? null : text.Trim() is { Length: > 0 } t && t.Length <= max ? t : null;

    private static JsonElement Rule(JsonElement? rule) => rule is { ValueKind: JsonValueKind.Object } r ? r : JsonDocument.Parse("{}").RootElement;

    private static (JsonElement Rule, bool Valid) CheckRule(JsonElement? json)
    {
        var rule = Rule(json);
        var parsed = Erp.Hrm.Application.Publications.PublicationRules.ParseRule(rule);
        return (rule, parsed.Error is null);
    }

    // ================================================================== directory (item 19)

    public async Task<PeopleResult> DirectoryAsync(Guid? companyId, Guid? unitId, Guid? locationId, string? search, int? limit, CancellationToken cancellationToken)
    {
        if (!await MayAsync(EngagementPermissions.DirectoryRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnEmploymentAsync(cancellationToken).ConfigureAwait(false);
        var company = own?.CompanyId ?? companyId;
        if (company is not { } c || (companyId is { } asked && own is not null && asked != own.CompanyId))
        {
            return Done(new { companyId = companyId, more = false, people = Array.Empty<object>() }); // one's own company only; another answers like an empty one
        }

        var today = await TodayAsync(c, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(limit ?? 50, 1, 200);
        var readable = await InScopeAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, "read", cancellationToken).ConfigureAwait(false);
        var query = from e in readable
                    join a in db.Set<EmploymentAssignment>().AsNoTracking() on e.Id equals a.EmploymentId
                    where e.CompanyId == c && Current.Contains(e.Status) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)
                    select new { e.Id, e.PersonId, e.EmployeeNo, a.OrgUnitId, a.LocationId, a.Title, a.PositionId };
        if (unitId is { } u)
        {
            var subtree = await org.SubtreesAsync([u], today, cancellationToken).ConfigureAwait(false);
            var ids = subtree.TryGetValue(u, out var set) ? set.ToList() : [u];
            query = query.Where(x => ids.Contains(x.OrgUnitId));
        }

        if (locationId is { } l)
        {
            query = query.Where(x => x.LocationId == l);
        }

        var term = search?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            query = query.Where(x => x.EmployeeNo == term || (x.Title != null && EF.Functions.ILike(x.Title, "%" + term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%")));
        }

        var rows = await query.OrderBy(x => x.EmployeeNo).Take(take + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var more = rows.Count > take;
        rows = [.. rows.Take(take)];
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var data = new Positions.StrengthData(db, scope, fields, org, accessLog);
        var cards = await data.CardsAsync(rows.Select(r => r.PersonId).ToList(), shown, cancellationToken).ConfigureAwait(false);
        await data.LogShownAsync(shown, "view", cards.Count, cancellationToken).ConfigureAwait(false);
        var records = await data.OrgRecordsAsync(rows.Select(r => r.OrgUnitId), rows.Where(r => r.LocationId is not null).Select(r => r.LocationId!.Value), cancellationToken).ConfigureAwait(false);
        return Done(new
        {
            companyId = c,
            more,
            people = rows.Select(r => new
            {
                employmentId = r.Id,
                employeeNo = r.EmployeeNo,
                name = cards.TryGetValue(r.PersonId, out var card) ? card.Name : null,
                nameLocal = cards.TryGetValue(r.PersonId, out var card2) ? card2.NameLocal : null,
                title = r.Title,
                unit = records.TryGetValue(r.OrgUnitId, out var unit) ? new { id = r.OrgUnitId, code = unit.Code, name = unit.Name } : null,
                location = r.LocationId is { } loc && records.TryGetValue(loc, out var place) ? new { id = loc, code = place.Code, name = place.Name } : null,
            }),
        });
    }
}
