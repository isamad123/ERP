using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Training;

internal sealed partial class TrainingService
{
    private static readonly string[] SeatHeld = ["enrolled", "attended", "completed", "failed", "no_show"];

    /// <summary>
    /// Training budget against actual cost by unit, course and month (slice S1.73d, FR-HRM-LND-09, R-1486). Actual is the cost of the seats held in sessions that began in the year (as the hours-and-cost report
    /// reads them); the budget is the customer's setting <c>hrm.lnd.budget_per_unit</c> (per unit and year, 0 = not set, no number built in). A unit's budget is compared only when every cost of the unit is in
    /// one currency (a budget has no currency of its own): otherwise the unit shows its costs per currency and no remainder. Exact decimal text.
    /// </summary>
    public async Task<PeopleResult> BudgetActualReportAsync(int? year, Guid? unitId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(LearningPermissions.ReadEnrolments, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var thisYear = clock.UtcNow.Year;
        var y = year ?? thisYear;
        if (y is < 2000 or > 2200)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["year"] = [TrainingRules.RangeInvalid] });
        }

        var enrolments = await scope.ApplyActionAsync(db.Set<SessionEnrollment>().AsNoTracking(), SessionEnrollmentAccess.Scope, LearningPermissions.ReadRecords, Source, cancellationToken).ConfigureAwait(false);
        var held = await (from e in enrolments
                          join s in db.Set<CourseSession>().AsNoTracking() on e.SessionId equals s.Id
                          where e.CostAmount != null && SeatHeld.Contains(e.Status) && s.StartAt >= new DateTimeOffset(y - 1, 12, 30, 0, 0, 0, TimeSpan.Zero) && s.StartAt < new DateTimeOffset(y + 1, 1, 2, 0, 0, 0, TimeSpan.Zero)
                          select new { e.EmploymentId, e.CompanyId, Cost = e.CostAmount!.Value, e.CurrencyCode, s.StartAt, s.CourseId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var zones = new Dictionary<Guid, TimeZoneInfo>();
        var spent = new List<(Guid Employment, Guid Company, decimal Amount, string Currency, DateOnly Day, Guid Course)>();
        foreach (var h in held)
        {
            if (!zones.TryGetValue(h.CompanyId, out var zone))
            {
                zones[h.CompanyId] = zone = await applier.ZoneAsync(h.CompanyId, cancellationToken).ConfigureAwait(false);
            }

            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.StartAt, zone).DateTime);
            if (day.Year == y)
            {
                spent.Add((h.EmploymentId, h.CompanyId, h.Cost, h.CurrencyCode ?? string.Empty, day, h.CourseId));
            }
        }

        var people = spent.Select(s => (s.Employment, s.Company)).Distinct().ToList();
        var units = await UnitsAsync(people, cancellationToken).ConfigureAwait(false);
        if (unitId is { } only)
        {
            spent = [.. spent.Where(s => units.GetValueOrDefault(s.Employment) == only)];
        }

        var unitNames = await UnitNamesAsync(units.Values, cancellationToken).ConfigureAwait(false);
        var courseIds = spent.Select(s => s.Course).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, cancellationToken).ConfigureAwait(false);
        var budgets = new Dictionary<Guid, decimal>();
        foreach (var company in spent.Select(s => s.Company).Distinct())
        {
            var value = (await settings.GetAsync(Contracts.Generated.HrmSettingKeys.HrmLndBudgetPerUnit, new SettingContext(company, null), cancellationToken).ConfigureAwait(false)).Value;
            budgets[company] = value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var d) ? d : 0m;
        }

        IEnumerable<object> PerCurrency(IEnumerable<(Guid Employment, Guid Company, decimal Amount, string Currency, DateOnly Day, Guid Course)> rows) =>
            rows.GroupBy(r => r.Currency).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { currency = g.Key, amount = Exact(g.Sum(x => x.Amount)) });

        var rowsByUnit = spent.GroupBy(s => units.GetValueOrDefault(s.Employment)).Select(g =>
        {
            var currencies = g.Select(x => x.Currency).Distinct().ToList();
            var budget = g.Select(x => budgets.GetValueOrDefault(x.Company)).FirstOrDefault();
            var comparable = budget > 0m && currencies.Count == 1;
            var actual = g.Sum(x => x.Amount);
            return new
            {
                unitId = g.Key,
                unitName = g.Key is { } u ? unitNames.GetValueOrDefault(u) : null,
                budget = budget > 0m ? Exact(budget) : null,
                actual = PerCurrency(g).ToList(),
                remaining = comparable ? Exact(budget - actual) : null,
                comparable,
                byMonth = g.GroupBy(x => x.Day.Month).OrderBy(m => m.Key).Select(m => new { month = m.Key.ToString("00", CultureInfo.InvariantCulture), cost = PerCurrency(m).ToList() }).ToList(),
                byCourse = g.GroupBy(x => x.Course).Select(c => new { courseId = c.Key, courseCode = courses.GetValueOrDefault(c.Key), cost = PerCurrency(c).ToList() }).OrderBy(c => c.courseCode, StringComparer.Ordinal).ToList(),
            };
        }).OrderBy(r => r.unitName, StringComparer.Ordinal).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { year = y, rows = rowsByUnit });
    }
}
