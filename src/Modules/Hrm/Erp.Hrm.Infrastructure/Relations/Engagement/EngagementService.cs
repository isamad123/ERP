using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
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
    ICallerAccess caller,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider keys,
    ICurrentDevice? device = null) : IEngagementService
{
    public const string Stale = "errors.data.concurrency_conflict";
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

    /// <summary>A draft the caller may manage, as they last saw it (G14, R-3690); an opened or closed one is never changed or removed.</summary>
    private async Task<(T? Row, PeopleResult? Failure)> DraftAsync<T>(Guid id, string permission, ScopeTarget<T> target, Func<T, string> status, Func<T, long> version, long? seen, CancellationToken ct)
        where T : class, Erp.BuildingBlocks.Domain.Entities.IEntity
    {
        if (!await MayAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var row = await db.Set<T>().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await AllowedAsync(row, target, "manage", ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (status(row) != "draft")
        {
            return (null, PeopleResult.Conflict(NotDraft));
        }

        return seen is { } v && v == version(row) ? (row, null) : (null, PeopleResult.Conflict(Stale));
    }

    private async Task<PeopleResult> SaveDraftAsync(object body, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Stale); // opened, changed or removed by somebody else in between
        }

        return Done(body);
    }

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
        if (company is not { } c || (companyId is { } asked && own is not null && asked != own.CompanyId)
            || !await caller.CoversCompanyAsync(EngagementPermissions.DirectoryRead, c, cancellationToken).ConfigureAwait(false)) // the right for this company (S1.84c, R-2600)
        {
            return Done(new { companyId = companyId, enabled = true, more = false, people = Array.Empty<object>() }); // one's own company only; another answers like an empty one
        }

        // S1.71a (R-1660): a phone follows its company's directory settings; the web directory is as before.
        var phone = device is not null && await device.FactsAsync(cancellationToken).ConfigureAwait(false) is not null;
        if (phone && !await PhoneDirectoryOnAsync(c, cancellationToken).ConfigureAwait(false))
        {
            return Done(new { companyId = c, enabled = false, more = false, people = Array.Empty<object>() });
        }

        var shownFields = phone ? await PhoneDirectoryFieldsAsync(c, cancellationToken).ConfigureAwait(false) : null;
        var today = await TodayAsync(c, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(limit ?? 50, 1, 200);

        // R-1651: the caller's data scope still says whose record is theirs to read in full (their own, a team, everybody for HR). Every other colleague of their own company is in
        // the staff directory with the minimal columns only, while the company keeps it on.
        var readable = await InScopeAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, "read", cancellationToken).ConfigureAwait(false);
        var on = await StaffDirectoryOnAsync(c, cancellationToken).ConfigureAwait(false);
        var staff = own is not null && on;
        var ownId = own?.Id ?? Guid.Empty;
        // Switched off, the directory is closed to every role but HR's (the holder of hrm.directory.manage); the records stay readable where they were.
        if ((!on && !await caller.CoversCompanyAsync(EngagementPermissions.DirectoryManage, c, cancellationToken).ConfigureAwait(false))
            || (!staff && !await readable.AnyAsync(e => e.CompanyId == c && e.Id != ownId, cancellationToken).ConfigureAwait(false)))
        {
            return Done(new { companyId = c, enabled = false, more = false, people = Array.Empty<object>() });
        }

        var population = staff ? db.Set<Employment>().AsNoTracking() : readable;
        var query = from e in population
                    join a in db.Set<EmploymentAssignment>().AsNoTracking() on e.Id equals a.EmploymentId
                    where e.CompanyId == c && Current.Contains(e.Status) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)
                    select new { e.Id, e.PersonId, e.EmployeeNo, a.OrgUnitId, a.LocationId, a.Title, a.PositionId, Assignment = a.Id };

        // The title is a minimal column every colleague sees, until the customer gives it a class: from then on the field rules of the job decide, row by row (R-3197).
        var titles = EmploymentAssignmentAccess.Fields.Find("title")?.FieldClass is null ? null
            : db.Set<EmploymentAssignment>().AsNoTracking().Where((await fields.PlanAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
                .RowsWhere("title", FieldAccessLevel.ReadOnly, coveredOnly: true));
        if (unitId is { } u)
        {
            var subtree = await org.SubtreesAsync([u], today, cancellationToken).ConfigureAwait(false);
            var ids = subtree.TryGetValue(u, out var set) ? set.ToList() : [u];
            query = query.Where(x => ids.Contains(x.OrgUnitId));
        }

        if (locationId is { } l)
        {
            query = query.Where(x => x.LocationId == l && readable.Any(e => e.Id == x.Id)); // a location is not a minimal column: filtering by it must not reveal it
        }

        bool Shows(string field) => shownFields is null || shownFields.Contains(field);
        var term = search?.Trim();
        var words = string.IsNullOrEmpty(term) ? [] : ListSearch.Fold(term).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0)
        {
            if (term!.Length is < DirectoryMatch.MinLength or > DirectoryMatch.MaxLength)
            {
                return Done(new { companyId = c, enabled = true, more = false, people = Array.Empty<object>() });
            }

            take = Math.Min(take, MaxSearchRows);

            // S1.71a (MOB-141, finding 6): number, title, or the start of a word of a name, folded for Arabic and Urdu (R-1710). A name is a candidate here only; it counts below
            // only where this caller is shown it. A number and a title count only where they are shown: searching never finds through a detail the answer leaves out.
            var named = db.Set<Person>().AsNoTracking();
            foreach (var word in words)
            {
                var start = DirectoryMatch.Pattern(word);
                var inside = "% " + start;
                named = named.Where(p =>
                    EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.FirstName), start) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.FirstName), inside)
                    || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.MiddleName!), start) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.MiddleName!), inside)
                    || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.LastName!), start) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.LastName!), inside)
                    || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.NameLocal!), start) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.NameLocal!), inside));
            }

            var byNumber = Shows("employee_no") ? term : null;
            var byTitle = Shows("title") ? ListSearch.Pattern(term) : null;
            var everyTitle = titles is null;
            var readTitles = titles ?? db.Set<EmploymentAssignment>().AsNoTracking();
            query = query.Where(x => (byNumber != null && x.EmployeeNo == byNumber && readable.Any(e => e.Id == x.Id))
                || (byTitle != null && x.Title != null && (everyTitle || readTitles.Any(t => t.Id == x.Assignment)) && EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(x.Title), byTitle))
                || named.Any(p => p.Id == x.PersonId));
        }

        var ordered = from x in query
                      join p in db.Set<Person>().AsNoTracking() on x.PersonId equals p.Id
                      orderby p.FirstName, p.LastName, x.EmployeeNo
                      select x;
        var rows = await ordered.Take(words.Length == 0 ? take + 1 : MaxSearchCandidates).ToListAsync(cancellationToken).ConfigureAwait(false);
        var cut = words.Length > 0 && rows.Count == MaxSearchCandidates;
        var rowIds = rows.Select(r => r.Id).ToList();
        var full = (await readable.Where(e => rowIds.Contains(e.Id)).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var assignmentIds = rows.Select(r => r.Assignment).ToList();
        var titled = titles is null ? null : (await titles.Where(t => assignmentIds.Contains(t.Id)).Select(t => t.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        bool ShowsTitle(Guid assignment) => Shows("title") && titled?.Contains(assignment) != false;
        var data = new Positions.StrengthData(db, scope, fields, org, accessLog);
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var cards = await data.CardsAsync(rows.Select(r => r.PersonId).ToList(), shown, cancellationToken).ConfigureAwait(false);
        if (staff)
        {
            await AddStaffNamesAsync(rows.Select(r => r.PersonId), c, cards, shown, cancellationToken).ConfigureAwait(false);
        }

        if (words.Length > 0)
        {
            // a row found only through a name the caller may not read (hidden or masked) is dropped: searching must not reveal it
            var folded = ListSearch.Fold(term!);
            rows = [.. rows.Where(r => (Shows("employee_no") && r.EmployeeNo == term && full.Contains(r.Id))
                || (ShowsTitle(r.Assignment) && r.Title is { } t && ListSearch.Fold(t).Contains(folded, StringComparison.OrdinalIgnoreCase))
                || (cards.TryGetValue(r.PersonId, out var k) && ListSearch.Fold($"{k.Name} {k.NameLocal}") is var names && words.All(w => DirectoryMatch.Starts(names, w))))];
        }

        var more = cut || rows.Count > take;
        rows = [.. rows.Take(take)];
        await data.LogShownAsync(shown, "view", rows.Count, cancellationToken).ConfigureAwait(false);
        if (titled is not null && rows.Count(r => r.Title is not null && ShowsTitle(r.Assignment)) is > 0 and var classedTitles)
        {
            await accessLog.RecordAsync(EmploymentAssignmentAccess.Fields.Resource, c, ["title"], "view", classedTitles, cancellationToken).ConfigureAwait(false);
        }

        var contacts = (Shows("work_phone") || Shows("work_email")) && (staff || full.Count > 0)
            ? await WorkContactsAsync(rows.Where(r => staff || full.Contains(r.Id)).Select(r => r.PersonId).ToList(), c, staff, cancellationToken).ConfigureAwait(false)
            : [];
        var records = await data.OrgRecordsAsync(rows.Select(r => r.OrgUnitId), rows.Where(r => r.LocationId is not null).Select(r => r.LocationId!.Value), cancellationToken).ConfigureAwait(false);
        return Done(new
        {
            companyId = c,
            enabled = true,
            more,
            people = rows.Select(r => new
            {
                employmentId = r.Id,
                employeeNo = Shows("employee_no") && full.Contains(r.Id) ? r.EmployeeNo : null,
                name = cards.TryGetValue(r.PersonId, out var card) ? card.Name : null,
                nameLocal = cards.TryGetValue(r.PersonId, out var card2) ? card2.NameLocal : null,
                title = ShowsTitle(r.Assignment) ? r.Title : null,
                unit = Shows("unit") && records.TryGetValue(r.OrgUnitId, out var unit) ? new { id = r.OrgUnitId, code = unit.Code, name = unit.Name } : null,
                location = Shows("location") && full.Contains(r.Id) && r.LocationId is { } loc && records.TryGetValue(loc, out var place) ? new { id = loc, code = place.Code, name = place.Name } : null,
                workPhone = Shows("work_phone") && contacts.TryGetValue(r.PersonId, out var at) ? at.Phone : null,
                workEmail = Shows("work_email") && contacts.TryGetValue(r.PersonId, out var by) ? by.Email : null,
            }),
        });
    }

    /// <summary>A name search scans at most this many candidates before the field rules are applied.</summary>
    private const int MaxSearchCandidates = 200;

    /// <summary>A search answers at most this many people (slice finding 4).</summary>
    private const int MaxSearchRows = 25;

    private async Task<bool> PhoneDirectoryOnAsync(Guid company, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmMobileDirectoryEnabled, new SettingContext(company, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;

    private async Task<HashSet<string>> PhoneDirectoryFieldsAsync(Guid company, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmMobileDirectoryFields, new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString() ?? string.Empty).ToHashSet(StringComparer.Ordinal) : [];
    }

    private async Task<bool> StaffDirectoryOnAsync(Guid company, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmDirectoryStaffEnabled, new SettingContext(company, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;

    /// <summary>The names of the colleagues the caller does not read in full (R-1651: the name is a minimal column), by the field rules of the roles the caller holds in the company.</summary>
    private async Task AddStaffNamesAsync(IEnumerable<Guid> personIds, Guid company, Dictionary<Guid, Positions.PersonCard> cards, SortedSet<string> shown, CancellationToken ct)
    {
        var missing = personIds.Distinct().Where(id => !cards.ContainsKey(id)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var access = await fields.ForAsync(PersonAccess.Fields, "read", company, ct).ConfigureAwait(false);
        foreach (var p in await db.Set<Person>().AsNoTracking().Where(p => missing.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false))
        {
            cards[p.Id] = new Positions.PersonCard(People.PersonNames.Display(p, access, shown), People.PersonNames.Part(access, "name_local", p.NameLocal, shown), null);
        }
    }

    /// <summary>
    /// The work telephone and work e-mail of each person (never a mobile, a home telephone or a personal e-mail), in the shape of a number or an address; the showing is access-logged
    /// once. With the staff directory on (R-1651) every colleague's are shown where the field rules of the caller's roles show the value. With it off they are judged row by row
    /// (R-611): only of persons whose contacts the caller may read, and only where the roles covering that row show the value (review S1.71 M1).
    /// </summary>
    private async Task<Dictionary<Guid, (string? Phone, string? Email)>> WorkContactsAsync(List<Guid> personIds, Guid company, bool staff, CancellationToken ct)
    {
        var result = new Dictionary<Guid, (string?, string?)>();
        if (personIds.Count == 0 || (!staff && !await MayAsync("hrm.person_contacts.read", ct).ConfigureAwait(false)))
        {
            return result;
        }

        var source = staff
            ? db.Set<PersonContact>().AsNoTracking()
            : await InScopeAsync(db.Set<PersonContact>().AsNoTracking(), PersonContactAccess.Scope, "read", ct).ConfigureAwait(false);
        var rows = await source.Where(x => personIds.Contains(x.PersonId) && (x.Kind == "phone_work" || x.Kind == "email_work"))
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        if (staff)
        {
            var access = await fields.ForAsync(PersonContactAccess.Fields, "read", company, ct).ConfigureAwait(false);
            if (access.Of("value") < FieldAccessLevel.ReadOnly)
            {
                return result;
            }
        }
        else if (rows.Count > 0)
        {
            var plan = await fields.PlanAsync(PersonContactAccess.Fields, PersonContactAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            var maps = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
            rows = [.. rows.Where((_, i) => maps[i].Of("value") >= FieldAccessLevel.ReadOnly)];
        }

        // R-1662: the work e-mail colleagues see is HR's entry. One the employee typed (marked on the row, whoever touched it since) is not shown.
        rows = [.. rows.Where(x => x.Kind != "email_work" || x.SelfEntered != true)];

        foreach (var group in rows.GroupBy(x => x.PersonId))
        {
            var phone = group.FirstOrDefault(x => x.Kind == "phone_work" && PhoneShape().IsMatch(x.Value))?.Value;
            var mail = group.FirstOrDefault(x => x.Kind == "email_work" && EmailShape().IsMatch(x.Value))?.Value;
            if (phone is not null || mail is not null)
            {
                result[group.Key] = (phone, mail);
            }
        }

        if (result.Count > 0)
        {
            await accessLog.RecordAsync(PersonContactAccess.Fields.Resource, null, ["value"], "view", result.Count, ct).ConfigureAwait(false);
        }

        return result;
    }

    [GeneratedRegex(@"^\+?[0-9 ()\-]{5,24}$")]
    private static partial Regex PhoneShape();

    [GeneratedRegex(@"^[^@\s<>,;""]{1,64}@[^@\s<>,;""]{1,255}$")]
    private static partial Regex EmailShape();
}
