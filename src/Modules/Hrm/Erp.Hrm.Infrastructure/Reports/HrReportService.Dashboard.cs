using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json.Nodes;
using System.Text.Json;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Contracts.Reports;
using Erp.Hrm.Infrastructure.Attendance.Reports;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.Leave.Reports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// The HR dashboard (slice S1.51b; FR-HRM-RPT-01, RPT-04, GHR-03, GHR-06). Every tile reads the same scoped query as the list behind it (<c>EmployeesAsync</c>, <c>MovementsQueryAsync</c>, <c>ExpiriesQueryAsync</c>,
/// the leave balance report), so a count equals its drill-down on the same data and a manager's tiles cover the team. Each tile names its drill-down: a report code and the filters that reproduce it. A
/// tile that needs something the caller may not read says so and shows no partial figure (the date of birth for the age mix; the leave report permission for leave liability). No pay or salary figure.
/// The leave value (R-199, R-502) is not worked out here (R-571, R-584): the tile shows leave units and a drill to <see cref="ILeaveLiabilityService"/>, which values on request.
/// </summary>
internal sealed partial class HrReportService
{
    private const int MostGroups = 100;
    private const int NextExpiries = 5;

    public async Task<PeopleResult> DashboardAsync(HrReportQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(HrReportPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var clean = new HrReportQuery
        {
            CompanyId = query.CompanyId, AsOf = query.AsOf, From = query.From, To = query.To, Days = query.Days, UnitId = query.UnitId, BranchId = query.BranchId, LocationId = query.LocationId, GradeId = query.GradeId,
        };
        var resolved = await ResolveAsync(HrReportCodes.EmployeeMaster, clean, cancellationToken).ConfigureAwait(false);
        if (resolved.Error is { } error)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [error.Field] = [error.Key] });
        }

        var f = resolved.Value!;
        var to = f.Base.To ?? f.Base.Today;
        var from = f.Base.From ?? DashboardRules.DefaultFrom(to);
        var days = f.Days ?? DefaultExpiryDays;
        var asOf = f.AsOf;

        var headcount = await HeadcountTileAsync(f, cancellationToken).ConfigureAwait(false);
        var movements = await MovementsTileAsync(f, from, to, cancellationToken).ConfigureAwait(false);
        var demographics = await DemographicsTileAsync(f, cancellationToken).ConfigureAwait(false);
        var attrition = await AttritionTileAsync(f, from, to, cancellationToken).ConfigureAwait(false);
        var leave = await LeaveTileAsync(f, cancellationToken).ConfigureAwait(false);
        var expiries = await ExpiriesTileAsync(f, days, cancellationToken).ConfigureAwait(false);
        await LogShownAsync(_namedRowsShown, null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            asOf,
            from,
            to,
            today = f.Base.Today,
            days,
            tiles = new { headcount, movements, demographics, attrition, leaveLiability = leave, expiries },
        });
    }

    /// <summary>The filters that reproduce a tile's rows in a report, as the report endpoint takes them.</summary>
    private static Dictionary<string, object?> Drill(HrFilters f, string code, Action<Dictionary<string, object?>>? more = null)
    {
        var b = f.Base;
        var query = new Dictionary<string, object?>
        {
            ["companyId"] = b.CompanyId, ["unitId"] = b.UnitId, ["branchId"] = b.BranchId, ["locationId"] = b.LocationId, ["gradeId"] = f.GradeId,
        };
        more?.Invoke(query);
        return new Dictionary<string, object?> { ["code"] = code, ["query"] = query.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value) };
    }

    private async Task<object> HeadcountTileAsync(HrFilters f, CancellationToken ct)
    {
        var q = await EmployeesAsync(f, ct).ConfigureAwait(false);
        var total = await q.LongCountAsync(ct).ConfigureAwait(false);
        var units = await q.GroupBy(r => r.OrgUnitId).Select(g => new { Id = g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
        var grades = await q.Maybe(await GradeReadableAsync(ct).ConfigureAwait(false)).GroupBy(r => r.GradeId).Select(g => new { Id = g.Key, N = g.LongCount(), Code = g.Max(x => x.GradeCode), Name = g.Max(x => x.GradeName) }).ToListAsync(ct).ConfigureAwait(false);
        var unitRows = units.Select(u => new StrengthRow { GroupBy = HrReportKinds.ByUnit, GroupId = u.Id, Headcount = u.N }).ToList();
        await NamesAsync(unitRows, ct).ConfigureAwait(false);
        string asOfText = f.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new
        {
            total,
            drill = Drill(f, HrReportCodes.EmployeeMaster, d => d["asOf"] = asOfText),
            byUnit = new
            {
                groups = unitRows.OrderByDescending(r => r.Headcount).ThenBy(r => r.Name ?? "￿", StringComparer.Ordinal).ThenBy(r => r.GroupId).Take(MostGroups)
                    .Select(r => new { id = r.GroupId, name = r.Name, count = r.Headcount, drill = r.GroupId is null ? null : Drill(f, HrReportCodes.EmployeeMaster, d => { d["asOf"] = asOfText; d["unitId"] = r.GroupId; }) }).ToList(),
                total = unitRows.Count,
            },
            byGrade = new
            {
                groups = grades.OrderByDescending(g => g.N).ThenBy(g => g.Code ?? "￿", StringComparer.Ordinal).ThenBy(g => g.Id).Take(MostGroups)
                    .Select(g => new { id = g.Id, code = g.Code, name = g.Name, count = g.N, drill = g.Id is null ? null : Drill(f, HrReportCodes.EmployeeMaster, d => { d["asOf"] = asOfText; d["gradeId"] = g.Id; }) }).ToList(),
                total = grades.Count,
            },
        };
    }

    private async Task<object> MovementsTileAsync(HrFilters f, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var q = (await MovementsQueryAsync(f, from, to, ct).ConfigureAwait(false)).Where(r => r.Movement == HrReportKinds.Joiner || r.Movement == HrReportKinds.Exit);
        var found = await q.GroupBy(r => new { r.EffectiveDate.Year, r.EffectiveDate.Month, r.Movement }).Select(g => new { g.Key.Year, g.Key.Month, g.Key.Movement, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
        var months = DashboardRules.Months(from, to).Select(m =>
        {
            var y = int.Parse(m.Month[..4], CultureInfo.InvariantCulture);
            var mo = int.Parse(m.Month[5..], CultureInfo.InvariantCulture);
            long Count(string kind) => found.Where(x => x.Year == y && x.Month == mo && x.Movement == kind).Sum(x => x.N);
            Dictionary<string, object?> Link(string kind) => Drill(f, HrReportCodes.Movements, d =>
            {
                d["from"] = m.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                d["to"] = m.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                d["kind"] = kind;
            });
            return new { month = m.Month, from = m.From, to = m.To, joiners = Count(HrReportKinds.Joiner), exits = Count(HrReportKinds.Exit), joinersDrill = Link(HrReportKinds.Joiner), exitsDrill = Link(HrReportKinds.Exit) };
        }).ToList();
        return new { months, joiners = months.Sum(m => m.joiners), exits = months.Sum(m => m.exits) };
    }

    private async Task<object> DemographicsTileAsync(HrFilters f, CancellationToken ct)
    {
        var q = await EmployeesAsync(f, ct).ConfigureAwait(false);
        var asOfText = f.AsOf.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var gender = await q.GroupBy(r => r.Gender).Select(g => new { g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
        var male = gender.Where(g => g.Key == "male").Sum(g => g.N);
        var female = gender.Where(g => g.Key == "female").Sum(g => g.N);
        var total = gender.Sum(g => g.N);
        object genderPart = new
        {
            male, female, other = total - male - female,
            maleDrill = Drill(f, HrReportCodes.EmployeeMaster, d => { d["asOf"] = asOfText; d["gender"] = "male"; }),
            femaleDrill = Drill(f, HrReportCodes.EmployeeMaster, d => { d["asOf"] = asOfText; d["gender"] = "female"; }),
        };

        // The age mix is a date of birth in disguise: shown only when the role may read it in every company in view, never as a partial count (GHR-06).
        if (!await BirthDatesReadableAsync(f, ct).ConfigureAwait(false))
        {
            return new { total, gender = genderPart, ageAvailable = false, ageBands = (object?)null, unknownAge = (long?)null };
        }

        var bands = DashboardRules.AgeBands;
        var asOf = f.AsOf;
        var counted = new List<object>();
        long known = 0;
        foreach (var band in bands)
        {
            var qb = q.Where(r => r.DateOfBirth != null);
            if (band.From is { } lo)
            {
                var latest = DashboardRules.BornOnOrBefore(asOf, lo);
                qb = qb.Where(r => r.DateOfBirth <= latest);
            }

            if (band.To is { } hi)
            {
                var earliest = DashboardRules.BornOnOrAfter(asOf, hi);
                qb = qb.Where(r => r.DateOfBirth >= earliest);
            }

            var n = await qb.LongCountAsync(ct).ConfigureAwait(false);
            known += n;
            counted.Add(new
            {
                from = band.From, to = band.To, count = n,
                drill = Drill(f, HrReportCodes.EmployeeMaster, d => { d["asOf"] = asOfText; d["ageFrom"] = band.From; d["ageTo"] = band.To; }),
            });
        }

        return new { total, gender = genderPart, ageAvailable = true, ageBands = (object?)counted, unknownAge = (long?)(total - known) };
    }

    private async Task<object> AttritionTileAsync(HrFilters f, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var leavers = await (await MovementsQueryAsync(f with { Base = f.Base with { Kind = HrReportKinds.Exit } }, from, to, ct).ConfigureAwait(false)).LongCountAsync(ct).ConfigureAwait(false);
        var openDay = from.AddDays(-1);
        var opening = await (await EmployeesAsync(f with { AsOf = openDay }, ct).ConfigureAwait(false)).LongCountAsync(ct).ConfigureAwait(false);
        var closing = await (await EmployeesAsync(f with { AsOf = to }, ct).ConfigureAwait(false)).LongCountAsync(ct).ConfigureAwait(false);
        var figures = DashboardRules.Attrition(leavers, opening, closing);
        string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new
        {
            leavers = figures.Leavers, opening = figures.Opening, closing = figures.Closing,
            average = figures.Average.ToString("0.0", CultureInfo.InvariantCulture), ratePercent = figures.RatePercent,
            formula = "leavers / ((opening + closing) / 2)",
            openingAsOf = openDay, closingAsOf = to,
            leaversDrill = Drill(f, HrReportCodes.Movements, d => { d["from"] = Day(from); d["to"] = Day(to); d["kind"] = HrReportKinds.Exit; }),
            openingDrill = Drill(f, HrReportCodes.EmployeeMaster, d => d["asOf"] = Day(openDay)),
            closingDrill = Drill(f, HrReportCodes.EmployeeMaster, d => d["asOf"] = Day(to)),
        };
    }

    private async Task<object> LeaveTileAsync(HrFilters f, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LeavePermissions.ReportsRead, ct).ConfigureAwait(false))
        {
            return new { available = false, reason = "permission" };
        }

        var b = f.Base;
        var leave = services.GetRequiredService<ILeaveReportService>();
        if (leave is not LeaveReportService report || await report.QuantitiesClosedAsync(ct).ConfigureAwait(false))
        {
            return new { available = false, reason = "permission" }; // R-3206: the tile adds up what the person may not read
        }

        var answered = await leave.RunAsync("balance_summary", new LeaveReportQuery { CompanyId = b.CompanyId, UnitId = b.UnitId }, 1, 0, ct).ConfigureAwait(false);
        if (answered.Outcome != PeopleOutcome.Done)
        {
            return new { available = false, reason = "permission" };
        }

        var node = JsonSerializer.SerializeToNode(answered.Body, JsonSerializerOptions.Web);
        var groups = node?["summary"]?["groups"]?.AsArray() ?? [];
        var byType = groups.OfType<JsonObject>()
            .GroupBy(g => (Code: g["leaveTypeCode"]!.GetValue<string>(), Unit: g["unit"]!.GetValue<string>()))
            .Select(g => new
            {
                code = g.Key.Code, unit = g.Key.Unit,
                people = g.Sum(x => x["people"]!.GetValue<long>()),
                balance = g.Sum(x => x["balance"]!.GetValue<decimal>()).ToString("0.####", CultureInfo.InvariantCulture),
            }).OrderBy(x => x.code, StringComparer.Ordinal).ToList();
        // R-3221: the leave years in force, as the report answers them; two when companies or leave types begin theirs in different months. The lists behind the tile ask for no year either, so they show the same rows.
        IReadOnlyList<int> years = groups.Count == 0 ? await services.GetRequiredService<LeaveYearsInForce>().YearsAsync(b.CompanyId, ct).ConfigureAwait(false)
            : [.. groups.OfType<JsonObject>().SelectMany(g => new[] { g["firstYear"]!.GetValue<int>(), g["lastYear"]!.GetValue<int>() }).Distinct().Order()];
        var drillQuery = new Dictionary<string, object?> { ["companyId"] = b.CompanyId, ["unitId"] = b.UnitId }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value);
        return new
        {
            available = true, leaveYear = years.Count == 1 ? years[0] : (int?)null, leaveYears = years, byType,
            valuationDrill = new Dictionary<string, object?> { ["code"] = LeaveLiabilityReport.Code, ["query"] = drillQuery },
            drill = new Dictionary<string, object?> { ["code"] = "balance_summary", ["query"] = drillQuery },
        };
    }

    // ---- contract and probation expiries ----

    private async Task<IQueryable<ExpiryRow>> ExpiriesQueryAsync(HrFilters f, CancellationToken ct)
    {
        var b = f.Base;
        var all = db.Database.SqlQueryRaw<ExpiryRow>("select * from hrm.rpt_hr_expiries").AsNoTracking();
        var scoped = await scope.ApplyAsync(all, Target<ExpiryRow>("hrm.employments", r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId), "read", Source, ct).ConfigureAwait(false);
        var from = b.From ?? b.Today;
        var to = b.To ?? b.Today.AddDays(f.Days ?? DefaultExpiryDays);
        return scoped.Between(r => r.EndDate, from, to)
            .Place(b, r => r.CompanyId, r => r.EmploymentId, r => r.OrgUnitId, r => r.BranchId, r => r.LocationId)
            .Maybe(b.Kind is { Length: > 0 } k ? (Expression<Func<ExpiryRow, bool>>)(r => r.Kind == k) : null)
            .Maybe(await SearchAsync<ExpiryRow>(b.Search, (r, t) => EF.Functions.ILike(r.EmployeeNo, t), (r, t) => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(r.FirstName + " " + (r.LastName ?? string.Empty)), t), ct).ConfigureAwait(false));
    }

    private async Task<ReportPage> ExpiriesAsync(HrFilters f, int skip, int take, bool summary, CancellationToken ct)
    {
        var q = await ExpiriesQueryAsync(f, ct).ConfigureAwait(false);
        var rows = await q.OrderBy(r => r.EndDate).ThenBy(r => r.EmployeeNo).ThenBy(r => r.EmploymentId).ThenBy(r => r.Kind).Skip(skip).Take(take + 1).ToListAsync(ct).ConfigureAwait(false);
        var more = rows.Count > take;
        if (more)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        foreach (var r in rows)
        {
            r.DaysToEnd = r.EndDate.DayNumber - f.Base.Today.DayNumber;
        }

        await NamesAsync(rows, ct).ConfigureAwait(false);
        await ShapeNamesAsync(rows, ct).ConfigureAwait(false);
        long total = 0;
        Dictionary<string, long>? sums = null;
        if (summary)
        {
            var byKind = await q.GroupBy(r => r.Kind).Select(g => new { g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
            sums = byKind.ToDictionary(x => "kind." + x.Key, x => x.N);
            total = byKind.Sum(x => x.N);
        }

        return new ReportPage([.. rows.Cast<object>()], more, total, sums);
    }

    private async Task<object> ExpiriesTileAsync(HrFilters f, int days, CancellationToken ct)
    {
        var window = f with { Days = days, Base = f.Base with { From = null, To = null, Kind = null } };
        var q = await ExpiriesQueryAsync(window, ct).ConfigureAwait(false);
        var byKind = await q.GroupBy(r => r.Kind).Select(g => new { g.Key, N = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
        long Of(string kind) => byKind.Where(x => x.Key == kind).Sum(x => x.N);
        var next = await q.OrderBy(r => r.EndDate).ThenBy(r => r.EmployeeNo).ThenBy(r => r.EmploymentId).ThenBy(r => r.Kind).Take(NextExpiries).ToListAsync(ct).ConfigureAwait(false);
        foreach (var r in next)
        {
            r.DaysToEnd = r.EndDate.DayNumber - f.Base.Today.DayNumber;
        }

        await NamesAsync(next, ct).ConfigureAwait(false);
        await ShapeNamesAsync(next, ct).ConfigureAwait(false);
        return new
        {
            days, contractEnd = Of(HrReportKinds.ContractEnd), probationEnd = Of(HrReportKinds.ProbationEnd), total = byKind.Sum(x => x.N),
            contractDrill = Drill(f, HrReportCodes.Expiries, d => { d["days"] = days; d["kind"] = HrReportKinds.ContractEnd; }),
            probationDrill = Drill(f, HrReportCodes.Expiries, d => { d["days"] = days; d["kind"] = HrReportKinds.ProbationEnd; }),
            drill = Drill(f, HrReportCodes.Expiries, d => d["days"] = days),
            next = next.Select(r => new { employmentId = r.EmploymentId, employeeNo = r.EmployeeNo, firstName = r.FirstName, lastName = r.LastName, kind = r.Kind, endDate = r.EndDate, daysToEnd = r.DaysToEnd, unitName = r.UnitName }).ToList(),
        };
    }
}
