using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Reports.Executive;

/// <summary>
/// The executive workspace (slice S1.69c items 12 to 17; FR-HRM-WSP-27 to -33, RPT-08 tiles, RPT-10; R-1390 to R-1398).
/// <list type="bullet">
/// <item>Every indicator is an entry of <see cref="ExecutiveIndicatorRegistry"/>, evaluated by the evaluator its entry names, through the existing scoped query of the list behind it with the data
/// scope of <c>hrm.executive_dashboard</c> in place of the list's own (never a new unscoped query): an executive sees aggregates over the scope of their role without reading a record.</item>
/// <item>Aggregated by default. A group (and the whole figure) covering fewer people than the floor <c>hrm.exec.min_group_size</c> (5 while not set) shows no number; when only one group of a
/// level would be hidden, the next smallest is hidden too, so the hidden one cannot be worked out from the total.</item>
/// <item>Drill-downs reach departments, locations and regions inside the caller's scope; a level, department, location or region outside it is "not found", never an empty answer. The individual
/// level is a link to the report behind the figure, offered only to a caller holding that report's permissions (the report applies its own scope and field rules).</item>
/// <item>The compensation figure is offered only when every pay result in view is readable with the salary class (never part of the people passed off as the whole); its view is logged.</item>
/// <item>The map is the S1.64c summary behind three switches (tenant switch, map permission, executive workspace); every view is logged with its purpose.</item>
/// </list>
/// The answer says when it was made and which tiles the phone may keep offline (aggregated, no pay figure).
/// </summary>
internal sealed partial class ExecutiveIndicatorService(
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    ILicensedFeatures licences,
    ISettings settings,
    ExecutiveIndicatorRegistry registry,
    IServiceProvider services,
    Generated.HrmDbContext db) : IExecutiveDashboard
{
    public const string PeriodOrder = "errors.hrm.report.range_order";
    public const string PeriodTooLong = "errors.hrm.report.range_too_long";
    public const string CompanyRequired = "errors.hrm.location.company_required";
    public const string PurposeRequired = "errors.hrm.exec.map_purpose_required";
    public const string LevelRequired = "errors.hrm.exec.level_required";
    public const int MostDays = 366;
    private const int MostGroups = 200;

    public async Task<PeopleResult> DashboardAsync(ExecutiveQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(ExecutivePermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var view = await ViewAsync(query, ct).ConfigureAwait(false);
        if (view.Refusal is not null)
        {
            return view.Refusal;
        }

        var v = view.Value!;
        var tiles = new List<object>();
        foreach (var entry in registry.Indicators.Where(e => query.Codes is not { Count: > 0 } codes || codes.Contains(e.Code, StringComparer.Ordinal)))
        {
            if (await TileAsync(entry, v, ct).ConfigureAwait(false) is { } tile)
            {
                tiles.Add(tile);
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            generatedAt = clock.UtcNow,
            today = v.Today,
            from = v.From,
            to = v.To,
            companyId = query.CompanyId,
            floor = v.Floor,
            tiles,
            map = await MapTileAsync(v, ct).ConfigureAwait(false),
            mobile = new { cacheHours = await CacheHoursAsync(ct).ConfigureAwait(false) }, // S1.69d (WSP-32): how long the phone may keep the cacheable tiles
        });
    }

    public async Task<PeopleResult> IndicatorAsync(string code, ExecutiveQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(ExecutivePermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (registry.Find(code) is not { } entry || !await OfferedAsync(entry, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (query.Level is not { Length: > 0 } level)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["level"] = [LevelRequired] });
        }

        // A level the indicator does not offer, or the individuals without the permissions of the report behind them: not found (WSP-28, item 13).
        var individual = level == ExecutiveLevels.Individual;
        if (individual ? !await IndividualAllowedAsync(entry, ct).ConfigureAwait(false) : !entry.Levels.Contains(level))
        {
            return PeopleResult.NotFound;
        }

        var view = await ViewAsync(query, ct).ConfigureAwait(false);
        if (view.Refusal is not null)
        {
            return view.Refusal;
        }

        var v = view.Value!;
        if (individual)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { code, level, generatedAt = clock.UtcNow, cacheable = false, drill = IndividualDrill(entry, v) });
        }

        var evaluated = await EvaluateAsync(entry, v, ct).ConfigureAwait(false);
        if (evaluated.Unavailable is { } hidden && Reasons.Hides(entry, hidden))
        {
            return PeopleResult.NotFound; // a figure of a field class that cannot be shown does not exist for this caller, whatever the reason (WSP-33: absent, not zero)
        }

        if (evaluated.Unavailable is { } reason)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { code, level, generatedAt = clock.UtcNow, cacheable = false, available = false, reason });
        }

        var shaped = await ShapeAsync(evaluated.Facts, v, ct).ConfigureAwait(false);
        if (NobodyPaid(entry, shaped))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { code, level, generatedAt = clock.UtcNow, cacheable = false, available = false, reason = Reasons.NoPayroll, about = evaluated.About?.Invoke([]) });
        }

        var (groups, rest, truncated) = shaped.Suppressed ? new ExecutiveGroups([], null, 0) : GroupsOf(shaped, level, v);
        var names = await NamesAsync(level, groups.Select(g => g.Key), ct).ConfigureAwait(false);
        await LogPayAsync(entry, shaped.Suppressed ? 0 : shaped.Total.Count, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code,
            level,
            generatedAt = clock.UtcNow,
            today = v.Today,
            from = entry.Period ? FromOf(entry, v) : (DateOnly?)null,
            to = entry.Period ? ToOf(entry, v) : (DateOnly?)null,
            unit = entry.Unit,
            definitionKey = entry.DefinitionKey,
            floor = v.Floor,
            cacheable = false, // a drill-down needs a connection (WSP-32)
            available = true,
            people = shaped.Suppressed ? (long?)null : ExecutiveRules.People(shaped.Total),
            suppressed = shaped.Suppressed,
            partial = shaped.Partial,
            groups = groups.Select(g => new
            {
                key = g.Key,
                name = g.Key is null ? null : names.GetValueOrDefault(g.Key),
                people = g.People,
                suppressed = g.Suppressed,
                values = g.Values is null ? null : Values(entry, g.Values),
                rates = g.Values is null ? null : Rates(entry, g.Values),
            }).ToList(),
            rest = RestOf(entry, rest, truncated),
            levels = entry.Levels,
        });
    }

    public async Task<PeopleResult> DefinitionsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(ExecutivePermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var shown = new List<object>();
        foreach (var e in registry.Indicators)
        {
            if (await OfferedAsync(e, cancellationToken).ConfigureAwait(false))
            {
                shown.Add(Definition(e));
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { definitions = shown });
    }

    /// <summary>The definition of an indicator as the dashboard and the definitions page both show it: every member comes from the one registry entry the figure is evaluated from (WSP-31).</summary>
    internal static object Definition(ExecutiveIndicator e) => new
    {
        code = e.Code,
        nameKey = e.NameKey,
        definitionKey = e.DefinitionKey,
        source = e.Source,
        measure = e.Measure,
        unit = e.Unit,
        values = e.Values,
        rates = e.Rates,
        levels = e.Levels,
        individualReport = e.Individual?.Report,
        fieldClass = e.FieldClass,
        period = e.Period,
        requirement = e.Requirement,
    };

    // ------------------------------------------------------------------ one tile

    private async Task<object?> TileAsync(ExecutiveIndicator entry, ViewOf v, CancellationToken ct)
    {
        if (!await OfferedAsync(entry, ct).ConfigureAwait(false))
        {
            return null; // not licensed, or (compensation) no salary class at all: the tile is not offered (WSP-33: absent, not zero)
        }

        var evaluated = await EvaluateAsync(entry, v, ct).ConfigureAwait(false);
        var individual = await IndividualAllowedAsync(entry, ct).ConfigureAwait(false);
        var common = new Dictionary<string, object?>
        {
            ["code"] = entry.Code,
            ["nameKey"] = entry.NameKey,
            ["unit"] = entry.Unit,
            ["definition"] = Definition(entry),
            ["asOf"] = clock.UtcNow,
            ["from"] = entry.Period ? FromOf(entry, v) : null,
            ["to"] = entry.Period ? ToOf(entry, v) : null,
            ["levels"] = individual ? [.. entry.Levels, ExecutiveLevels.Individual] : entry.Levels,
            ["individual"] = individual ? IndividualDrill(entry, v) : null,
            ["cacheable"] = entry.Cacheable && entry.FieldClass is null,
        };
        if (evaluated.Unavailable is { } reason)
        {
            if (Reasons.Hides(entry, reason))
            {
                return null; // compensation figures appear only for roles granted salary permission over everyone in view (WSP-33): no tile, not even to say there is nothing
            }

            common["available"] = false;
            common["reason"] = reason;
            if (evaluated.ByCurrency is { } currencies)
            {
                await ByCurrencyAsync(entry, evaluated, currencies, v, common, ct).ConfigureAwait(false);
            }

            return common;
        }

        var shaped = await ShapeAsync(evaluated.Facts, v, ct).ConfigureAwait(false);
        if (NobodyPaid(entry, shaped))
        {
            common["available"] = false;
            common["reason"] = Reasons.NoPayroll;
            common["about"] = evaluated.About?.Invoke([]);
            return common;
        }

        var shown = !shaped.Suppressed;
        var sums = ExecutiveRules.Sum(shaped.Total);
        common["available"] = true;
        common["people"] = shown ? ExecutiveRules.People(shaped.Total) : null;
        common["suppressed"] = !shown;
        common["partial"] = shaped.Partial;
        common["values"] = shown ? Values(entry, sums) : null;
        common["rates"] = shown ? Rates(entry, sums) : null;
        if (shown && entry.TileLevel is { } level)
        {
            var (groups, rest, truncated) = GroupsOf(shaped, level, v);
            var names = await NamesAsync(level, groups.Select(g => g.Key), ct).ConfigureAwait(false);
            common["breakdown"] = new
            {
                level,
                groups = groups.Select(g => new { key = g.Key, name = g.Key is null ? null : names.GetValueOrDefault(g.Key), people = g.People, suppressed = g.Suppressed, values = g.Values is null ? null : Values(entry, g.Values) }).ToList(),
                rest = RestOf(entry, rest, truncated),
            };
        }

        // Categories are one answer per company (R-1399): only for one whole company, never inside a place or across companies.
        if (shown && v.Whole && evaluated.Categories is { } categories)
        {
            common["categories"] = categories(shaped.Total, v.Floor);
        }

        if (evaluated.Series is { } series)
        {
            common["series"] = series;
        }

        if (shown && evaluated.About is { } about)
        {
            common["about"] = about(shaped.Total);
        }

        await LogPayAsync(entry, shown ? shaped.Total.Count : 0, ct).ConfigureAwait(false);
        return common;
    }

    /// <summary>
    /// One figure for each currency (R-3549): each is an indicator of its own under the privacy pattern, and no sum of them exists anywhere. A currency paid to fewer people than the floor is not named;
    /// the answer says that something is left out.
    /// </summary>
    private async Task ByCurrencyAsync(
        ExecutiveIndicator entry, Evaluated evaluated, IReadOnlyList<(string Currency, List<ExecutiveFact> Facts)> currencies, ViewOf v, Dictionary<string, object?> common, CancellationToken ct)
    {
        var figures = new List<object>();
        var shown = new List<ExecutiveFact>();
        var partial = false;
        foreach (var (currency, facts) in currencies)
        {
            var shaped = await ShapeAsync(facts, v, ct).ConfigureAwait(false);
            partial |= shaped.Partial || shaped.Suppressed;
            if (shaped.Suppressed || shaped.Total.Count == 0)
            {
                continue;
            }

            shown.AddRange(shaped.Total);
            figures.Add(new { currency, people = ExecutiveRules.People(shaped.Total), values = Values(entry, ExecutiveRules.Sum(shaped.Total)) });
        }

        if (figures.Count == 0 && !partial)
        {
            common["reason"] = Reasons.NoPayroll; // nobody of the place asked for was paid: there are no currencies to speak of (R-3583)
        }
        else
        {
            common["byCurrency"] = figures;
            common["partial"] = partial;
        }

        common["about"] = evaluated.About?.Invoke(shown);
        await LogPayAsync(entry, shown.Count, ct).ConfigureAwait(false);
    }

    /// <summary>Whether a pay figure has nobody behind it in the place asked for: then nothing was paid yet, which is not an amount of 0 (R-3583). People who are hidden by the floor are not "nobody".</summary>
    private static bool NobodyPaid(ExecutiveIndicator entry, ExecutiveShape shaped) => entry.FieldClass is not null && !shaped.Suppressed && !shaped.Partial && shaped.Total.Count == 0;

    // ------------------------------------------------------------------ the privacy pattern (R-1393, R-1399)

    private async Task<ExecutiveShape> ShapeAsync(IReadOnlyList<ExecutiveFact> facts, ViewOf v, CancellationToken ct) =>
        ExecutiveRules.Shape(facts, ExecutiveRules.Protect(facts, await CompanyOfAsync(facts, v, ct).ConfigureAwait(false), v.Floor), v.HasPlace ? v.InPlace : null, v.Floor);

    private static ExecutiveGroups GroupsOf(ExecutiveShape s, string level, ViewOf v) => ExecutiveRules.Groups(s, level, v.RegionOf, v.Floor, MostGroups);

    private static object? RestOf(ExecutiveIndicator entry, ExecutiveGroup? rest, int truncated) => rest is null ? null : new
    {
        people = rest.People,
        suppressed = rest.Suppressed,
        values = rest.Values is null ? null : Values(entry, rest.Values),
        truncated,
    };

    /// <summary>The company of each fact: the one company asked for or in view, else the company of its unit, of its location, or of its employment.</summary>
    private async Task<Func<ExecutiveFact, Guid?>> CompanyOfAsync(IReadOnlyList<ExecutiveFact> facts, ViewOf v, CancellationToken ct)
    {
        if (v.Query.CompanyId is { } asked)
        {
            return _ => asked;
        }

        if (v.People.Select(p => p.CompanyId).Distinct().Take(2).ToList() is [var only])
        {
            return _ => only;
        }

        var units = facts.Select(f => f.UnitId).OfType<Guid>().Where(u => !_companyOf.ContainsKey(u)).Distinct().ToList();
        if (units.Count > 0)
        {
            foreach (var r in await org.FindAsync(OrgRecordKind.OrgUnit, units, ct).ConfigureAwait(false))
            {
                _companyOf[r.Id] = r.CompanyId;
            }
        }

        var locations = facts.Where(f => f.UnitId is null).Select(f => f.LocationId).OfType<Guid>().Where(l => !_companyOf.ContainsKey(l)).Distinct().ToList();
        if (locations.Count > 0)
        {
            foreach (var r in await org.FindAsync(OrgRecordKind.Location, locations, ct).ConfigureAwait(false))
            {
                _companyOf[r.Id] = r.CompanyId;
            }
        }

        var employments = facts.Where(f => f.UnitId is null && f.LocationId is null).Select(f => f.EmploymentId).OfType<Guid>().Where(e => !_companyOf.ContainsKey(e)).Distinct().ToList();
        if (employments.Count > 0)
        {
            foreach (var e in await db.Set<Employment>().AsNoTracking().Where(e => employments.Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false))
            {
                _companyOf[e.Id] = e.CompanyId;
            }
        }

        return f => (f.UnitId ?? f.LocationId ?? f.EmploymentId) is { } id && _companyOf.TryGetValue(id, out var company) ? company : null;
    }

    private readonly Dictionary<Guid, Guid> _companyOf = [];

    /// <summary>Whether an indicator is offered at all: its licence, and for a figure of the salary class at least the salary class somewhere (the full check is per figure).</summary>
    private async Task<bool> OfferedAsync(ExecutiveIndicator entry, CancellationToken ct) =>
        await licences.IsLicensedAsync(entry.Licence, ct).ConfigureAwait(false);

    private async Task<bool> IndividualAllowedAsync(ExecutiveIndicator entry, CancellationToken ct)
    {
        if (entry.Individual is not { } individual)
        {
            return false;
        }

        foreach (var permission in individual.Permissions)
        {
            if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The report behind a figure and the filters that reproduce its place and period: the screen opens it, and the report applies its own permission, scope and field rules.</summary>
    private static object IndividualDrill(ExecutiveIndicator entry, ViewOf v)
    {
        var query = new Dictionary<string, object?>
        {
            ["companyId"] = v.Query.CompanyId, ["unitId"] = v.Query.UnitId, ["locationId"] = v.Query.LocationId,
            ["from"] = entry.Period ? FromOf(entry, v).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            ["to"] = entry.Period ? ToOf(entry, v).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
        };
        return new { report = entry.Individual!.Report, query = query.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value) };
    }

    /// <summary>
    /// The days a figure covers (R-1409): the monthly muster counts whole calendar months, so its figures (absenteeism, field activity, whose task events follow it) cover from the first day of the
    /// month of "from" to the last day of the month of "to", and the answer says so; every other figure covers the days asked.
    /// </summary>
    private static bool Monthly(ExecutiveIndicator entry) => entry.Source is "attendance.monthly" or "field.activity";

    private static DateOnly FromOf(ExecutiveIndicator entry, ViewOf v) => Monthly(entry) ? v.MonthFrom : v.From;

    private static DateOnly ToOf(ExecutiveIndicator entry, ViewOf v) => Monthly(entry) ? v.MonthTo : v.To;

    private static Dictionary<string, string> Values(ExecutiveIndicator entry, IReadOnlyDictionary<string, decimal> sums) =>
        entry.Values.ToDictionary(n => n, n => ExecutiveRules.Exact(sums.GetValueOrDefault(n)), StringComparer.Ordinal);

    private static Dictionary<string, string?> Rates(ExecutiveIndicator entry, IReadOnlyDictionary<string, decimal> sums) =>
        entry.Rates.ToDictionary(r => r.Key, r => ExecutiveRules.Percent(sums.GetValueOrDefault(r.Value[0]), sums.GetValueOrDefault(r.Value[1])), StringComparer.Ordinal);

    /// <summary>The access log of a pay figure (GHR-06): one row per answer that showed pay totals, before the answer leaves.</summary>
    private async Task LogPayAsync(ExecutiveIndicator entry, int results, CancellationToken ct)
    {
        if (entry.FieldClass == ExecutiveIndicatorRegistry.SalaryClass && results > 0)
        {
            await accessLog.RecordAsync("hrm.pay_results", null, ["gross", "net", "employer_cost"], "view", results, null, "executive_aggregate", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The names of the groups of a level in every language the organization keeps (review L4: the screen picks the reader's language): departments and locations from the organization, with
    /// the code where a record has no name; a region is its code.
    /// </summary>
    private async Task<Dictionary<string, IReadOnlyDictionary<string, string>>> NamesAsync(string level, IEnumerable<string?> keys, CancellationToken ct)
    {
        var wanted = keys.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (level == ExecutiveLevels.Region || wanted.Count == 0)
        {
            return wanted.ToDictionary(k => k, k => (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["en"] = k }, StringComparer.Ordinal);
        }

        var kind = level == ExecutiveLevels.Department ? OrgRecordKind.OrgUnit : OrgRecordKind.Location;
        var ids = wanted.Select(k => Guid.Parse(k, CultureInfo.InvariantCulture)).ToList();
        return (await org.FindAsync(kind, ids, ct).ConfigureAwait(false)).ToDictionary(
            r => r.Id.ToString(),
            r => r.Name.Any(n => !string.IsNullOrWhiteSpace(n.Value)) ? r.Name : (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { ["en"] = r.Code },
            StringComparer.Ordinal);
    }

    // ------------------------------------------------------------------ the caller's view

    /// <summary>Why a figure is not shown (never a zero in its place).</summary>
    internal static class Reasons
    {
        public const string SalaryClass = "salary_class";
        public const string TooLarge = "too_large";
        public const string NoData = "no_data";
        public const string Unavailable = "unavailable";
        public const string MixedCurrency = "mixed_currency";
        public const string NoPayroll = "no_payroll";

        /// <summary>The reasons a salary figure gives no sign of existing (the salary class is not proven, or nothing was paid): the tile is absent and its drill-down not found.</summary>
        public static bool Hides(ExecutiveIndicator entry, string reason) => entry.FieldClass is not null && reason is SalaryClass or NoData or Unavailable;
    }

    /// <summary>
    /// What the caller sees: the day, the period, the floor in force, the people of the caller's executive scope today (their companies, units, locations and regions), and the place the
    /// drill-down stays inside.
    /// </summary>
    private sealed record ViewOf(
        ExecutiveQuery Query, DateOnly Today, DateOnly From, DateOnly To, int Floor, IReadOnlyList<EmployeeCell> People, IReadOnlyDictionary<Guid, string> Regions, IReadOnlySet<Guid>? Department)
    {
        public string? RegionOf(Guid location) => Regions.GetValueOrDefault(location);

        /// <summary>The first day of the month of <see cref="From"/> and the last day of the month of <see cref="To"/> (the monthly muster's whole months).</summary>
        public DateOnly MonthFrom => new(From.Year, From.Month, 1);

        public DateOnly MonthTo => new DateOnly(To.Year, To.Month, 1).AddMonths(1).AddDays(-1);

        /// <summary>Whether the answer is about a department, location or region (only kept cells, R-1399).</summary>
        public bool HasPlace => Query.UnitId is not null || Query.LocationId is not null || Query.Region is not null;

        /// <summary>Whether the answer is about one whole company, the only answers that list categories or months (R-1399).</summary>
        public bool Whole => !HasPlace && (Query.CompanyId is not null || People.Select(p => p.CompanyId).Distinct().Count() <= 1);

        /// <summary>The facts inside the asked department (the unit and every unit below it, review L1), location and region.</summary>
        public bool InPlace(ExecutiveFact f) =>
            (Department is null || (f.UnitId is { } u && Department.Contains(u)))
            && (Query.LocationId is null || f.LocationId == Query.LocationId)
            && (Query.Region is null || (f.LocationId is { } l && RegionOf(l) == Query.Region));
    }

    private async Task<(ViewOf? Value, PeopleResult? Refusal)> ViewAsync(ExecutiveQuery q, CancellationToken ct)
    {
        var hr = Hr();
        var today = await hr.ExecutiveTodayAsync(q.CompanyId, ct).ConfigureAwait(false);
        var to = q.To ?? today;
        var from = q.From ?? new DateOnly(to.Year, to.Month, 1).AddMonths(-2);
        if (to < from)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [PeriodOrder] }));
        }

        if (to.DayNumber - from.DayNumber + 1 > MostDays)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [PeriodTooLong] }));
        }

        var people = await hr.ExecutiveEmployeesAsync(q.CompanyId, today, ExecutivePermissions.Resource, ct).ConfigureAwait(false);

        // A company, department, location or region the caller's scope does not reach today is "not found", not an empty answer (item 13).
        var locations = people.Select(p => p.LocationId).OfType<Guid>().Distinct().ToList();
        var regions = locations.Count == 0 ? new Dictionary<Guid, string>() : (await org.RegionsAsync(locations, ct).ConfigureAwait(false)).ToDictionary(x => x.Key, x => x.Value);
        IReadOnlySet<Guid>? department = null;
        if (q.UnitId is { } root)
        {
            department = (await org.SubtreesAsync([root], today, ct).ConfigureAwait(false)).GetValueOrDefault(root) ?? new HashSet<Guid> { root };
        }

        if ((q.CompanyId is { } company && !people.Any(p => p.CompanyId == company))
            || (department is not null && !people.Any(p => p.UnitId is { } u && department.Contains(u)))
            || (q.LocationId is { } location && !people.Any(p => p.LocationId == location))
            || (q.Region is { } region && !regions.Values.Contains(region, StringComparer.Ordinal)))
        {
            return (null, PeopleResult.NotFound);
        }

        var companies = q.CompanyId is { } one ? [one] : people.Select(p => p.CompanyId).Distinct().ToList();
        var floors = new List<int>();
        foreach (var c in companies)
        {
            floors.Add(await IntAsync(HrmSettingKeys.HrmExecMinGroupSize, c, ct).ConfigureAwait(false));
        }

        return (new ViewOf(q, today, from, to, ExecutiveRules.Floor(floors), people, regions, department), null);
    }

    /// <summary>Hours the phone may keep the cacheable tiles (tenant setting <c>hrm.mobile.workspace_cache_hours</c>; 0 = none; bounded as the setting is).</summary>
    private async Task<int> CacheHoursAsync(CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmMobileWorkspaceCacheHours, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? Math.Clamp(n, 0, 168) : 0;
    }

    private async Task<int> IntAsync(string key, Guid company, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    }

    private async Task<string?> TextAsync(string key, Guid company, CancellationToken ct)
    {
        var value = (await settings.GetAsync(key, new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private async Task<bool> BoolAsync(string key, Guid company, CancellationToken ct) =>
        (await settings.GetAsync(key, new SettingContext(company, null), ct).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True;

    // ------------------------------------------------------------------ the executive map (item 15)

    /// <summary>
    /// The map tile (WSP-30, MD-17; R-1396): offered only with all three switches, the tenant switch <c>hrm.att.map_executive_enabled</c> of the company, the permission
    /// <c>hrm.location_map.executive</c> and the executive workspace itself. Aggregated per site by default; event level only while <c>hrm.att.map_executive_level</c> says <c>event</c> and the
    /// caller holds <c>hrm.location_map.read</c>, whose map applies its own scope and evidence rules.
    /// </summary>
    private async Task<object> MapTileAsync(ViewOf v, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.MapExecutive, ct).ConfigureAwait(false))
        {
            return new { offered = false, reason = "permission" };
        }

        var companies = v.Query.CompanyId is { } one ? [one] : v.People.Select(p => p.CompanyId).Distinct().OrderBy(c => c).ToList();
        var on = new List<Guid>();
        foreach (var c in companies)
        {
            if (await BoolAsync(HrmSettingKeys.HrmAttMapExecutiveEnabled, c, ct).ConfigureAwait(false))
            {
                on.Add(c);
            }
        }

        if (on.Count == 0)
        {
            return new { offered = false, reason = "switched_off" };
        }

        var eventLevel = new List<Guid>();
        if (await permissions.HasPermissionAsync(LocationPermissions.MapRead, ct).ConfigureAwait(false))
        {
            foreach (var c in on)
            {
                if (await TextAsync(HrmSettingKeys.HrmAttMapExecutiveLevel, c, ct).ConfigureAwait(false) == MapLevels.Event)
                {
                    eventLevel.Add(c);
                }
            }
        }

        return new { offered = true, companies = on, eventLevelCompanies = eventLevel, cacheable = false };
    }

    public async Task<PeopleResult> MapAsync(ExecutiveMapQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(ExecutivePermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (query.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        var purpose = string.IsNullOrWhiteSpace(query.Purpose) ? null : query.Purpose.Trim();
        if (purpose is null && await BoolAsync(HrmSettingKeys.HrmAttEvidencePurposeRequired, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["purpose"] = [PurposeRequired] });
        }

        // The S1.64c summary checks its own permission and the tenant switch (403, errors.hrm.location.executive_off while off).
        var answer = await services.GetRequiredServiceOf<ILocationMapService>().SummaryAsync(company, query.Date, ct).ConfigureAwait(false);
        if (answer.Outcome != PeopleOutcome.Done)
        {
            return answer;
        }

        var level = await permissions.HasPermissionAsync(LocationPermissions.MapRead, ct).ConfigureAwait(false)
            && await TextAsync(HrmSettingKeys.HrmAttMapExecutiveLevel, company, ct).ConfigureAwait(false) == MapLevels.Event
            ? MapLevels.Event : MapLevels.Aggregated;
        var date = query.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "today";
        var floor = ExecutiveRules.Floor(await IntAsync(HrmSettingKeys.HrmExecMinGroupSize, company, ct).ConfigureAwait(false));
        await accessLog.RecordAsync("hrm.location_evidence", null, ["site_counts"], "view", 1, purpose, $"executive_summary company={company} date={date}", ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { level, cacheable = false, generatedAt = clock.UtcNow, floor, summary = answer.Body });
    }

    /// <summary>
    /// The S1.64c summary with the small-group floor on each site (review M1, R-1400): a site where fewer people punched than the floor shows no counts, and when only one site would be hidden the
    /// next smallest is hidden too. The site list (names and places) stays: it is the organization, not people.
    /// </summary>
    internal static object FloorSites(object? summary, int floor)
    {
        var body = JsonSerializer.SerializeToElement(summary, MapJson);
        var sites = body.TryGetProperty("bySite", out var by) && by.ValueKind == JsonValueKind.Array ? by.EnumerateArray().ToList() : [];
        long Count(JsonElement e, string name) => e.TryGetProperty(name, out var n) && n.TryGetInt64(out var x) ? x : 0;
        var groups = ExecutiveRules.Suppress(
            [.. sites.Select(e => ((string?)e.GetProperty("siteId").ToString(), Count(e, "people"), new Dictionary<string, decimal>(StringComparer.Ordinal) { ["punches"] = Count(e, "punches") }))], floor);
        var shown = sites.Zip(groups, (e, g) => g.Suppressed
            ? (object)new { siteId = e.GetProperty("siteId"), suppressed = true }
            : new { siteId = e.GetProperty("siteId"), punches = Count(e, "punches"), people = Count(e, "people"), inside = Count(e, "inside"), outside = Count(e, "outside"), atFieldDuty = Count(e, "atFieldDuty"), exceptions = Count(e, "exceptions"), sentLater = Count(e, "sentLater"), suppressed = false }).ToList();
        return new
        {
            companyId = body.TryGetProperty("companyId", out var c) ? c : default,
            date = body.TryGetProperty("date", out var d) ? d : default,
            sites = body.TryGetProperty("sites", out var s) ? s : default,
            bySite = shown,
        };
    }

    private static readonly JsonSerializerOptions MapJson = new(JsonSerializerDefaults.Web);

    /// <summary>The values of <c>hrm.att.map_executive_level</c>.</summary>
    internal static class MapLevels
    {
        public const string Aggregated = "aggregated";
        public const string Event = "event";
    }

    private HrReportService Hr() => services.GetRequiredServiceOf<HrReportService>();
}

/// <summary>Resolves a registered service (the executive service reaches the report services' internal readers through their registrations).</summary>
internal static class ExecutiveServiceLookup
{
    public static T GetRequiredServiceOf<T>(this IServiceProvider services)
        where T : notnull => (T)(services.GetService(typeof(T)) ?? throw new InvalidOperationException(typeof(T).Name + " is not registered."));
}
