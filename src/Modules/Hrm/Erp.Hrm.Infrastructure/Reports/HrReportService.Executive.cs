using Erp.Hrm.Application.Reports;
using Erp.Hrm.Contracts.Reports;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>The employees as of a day counted per unit, location, status, grade and employee type (one cell per combination; every person is in exactly one cell).</summary>
internal sealed record EmployeeCell(Guid CompanyId, Guid? UnitId, Guid? LocationId, string Status, string? GradeCode, string EmployeeType, long People);

/// <summary>One employee row's dates and place (the workforce trend, S1.69c).</summary>
internal sealed record EmployeeSpan(Guid? UnitId, Guid? LocationId, DateOnly JoiningDate, DateOnly? SeparationDate, DateOnly? AssignedFrom, DateOnly? AssignedTo);

/// <summary>Joiners and leavers of a month counted per unit and location.</summary>
internal sealed record MovementCell(int Year, int Month, string Movement, Guid? UnitId, Guid? LocationId, long People);

/// <summary>
/// The executive workspace's reads of the employee master and movements (slice S1.69c item 12; R-1390): the very queries of the reports (<c>EmployeesAsync</c>, <c>MovementsQueryAsync</c>:
/// as of a day, employed that day, the assignment in force that day) with the data scope of another resource in place of the report's own, so an executive sees aggregates over the scope of
/// <c>hrm.executive_dashboard</c> without the right to read an employee record. Only counts leave here, never a row.
/// </summary>
internal sealed partial class HrReportService
{
    /// <summary>The company's today (all companies: the UTC date, as the reports do).</summary>
    internal Task<DateOnly> ExecutiveTodayAsync(Guid? companyId, CancellationToken ct) =>
        companyId is { } company ? applier.TodayAsync(company, clock.UtcNow, ct) : Task.FromResult(DateOnly.FromDateTime(clock.UtcNow.UtcDateTime));

    internal async Task<IReadOnlyList<EmployeeCell>> ExecutiveEmployeesAsync(Guid? companyId, DateOnly asOf, string resource, CancellationToken ct)
    {
        var q = await EmployeesAsync(await FiltersAsync(companyId, asOf, ct).ConfigureAwait(false), ct, resource).ConfigureAwait(false);
        return await q.GroupBy(r => new { r.CompanyId, r.OrgUnitId, r.LocationId, r.Status, r.GradeCode, r.EmployeeType })
            .Select(g => new EmployeeCell(g.Key.CompanyId, g.Key.OrgUnitId, g.Key.LocationId, g.Key.Status, g.Key.GradeCode, g.Key.EmployeeType, g.LongCount()))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The number of employees as of a day (the trend's month ends).</summary>
    internal async Task<long> ExecutiveHeadcountAsync(Guid? companyId, DateOnly asOf, string resource, CancellationToken ct) =>
        await (await EmployeesAsync(await FiltersAsync(companyId, asOf, ct).ConfigureAwait(false), ct, resource).ConfigureAwait(false)).LongCountAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// The employee rows (one per assignment span) that could be employed on some day from <paramref name="from"/> to <paramref name="to"/>, with their dates and place: the workforce trend counts
    /// each month end in memory with the employee master's own rule (<see cref="EmployedOn"/>), one read instead of one per month (S1.69c, R-1398).
    /// </summary>
    internal async Task<IReadOnlyList<EmployeeSpan>> ExecutiveSpansAsync(Guid? companyId, DateOnly from, DateOnly to, string resource, CancellationToken ct)
    {
        var q = await ScopedEmployeesAsync(ct, resource).ConfigureAwait(false);
        if (companyId is { } company)
        {
            q = q.Where(r => r.CompanyId == company);
        }

        return await q.Where(r => r.JoiningDate <= to && (r.SeparationDate == null || r.SeparationDate >= from) && r.AssignedFrom <= to && (r.AssignedTo == null || r.AssignedTo > from))
            .Select(r => new EmployeeSpan(r.OrgUnitId, r.LocationId, r.JoiningDate, r.SeparationDate, r.AssignedFrom, r.AssignedTo))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The employee master's "as of a day" (GHR-03): employed that day (joined, not yet left) and the assignment span in force that day; the same predicate as <c>EmployeesAsync</c>.</summary>
    internal static bool EmployedOn(EmployeeSpan r, DateOnly asOf) =>
        r.JoiningDate <= asOf && (r.SeparationDate == null || r.SeparationDate >= asOf) && r.AssignedFrom <= asOf && (r.AssignedTo == null || r.AssignedTo > asOf);

    /// <summary>Joiners and leavers from <paramref name="from"/> to <paramref name="to"/>, by month, unit and location.</summary>
    internal async Task<IReadOnlyList<MovementCell>> ExecutiveMovementsAsync(Guid? companyId, DateOnly from, DateOnly to, string resource, CancellationToken ct)
    {
        var q = (await MovementsQueryAsync(await FiltersAsync(companyId, to, ct).ConfigureAwait(false), from, to, ct, resource).ConfigureAwait(false))
            .Where(r => r.Movement == HrReportKinds.Joiner || r.Movement == HrReportKinds.Exit);
        return await q.GroupBy(r => new { r.EffectiveDate.Year, r.EffectiveDate.Month, r.Movement, r.OrgUnitId, r.LocationId })
            .Select(g => new MovementCell(g.Key.Year, g.Key.Month, g.Key.Movement, g.Key.OrgUnitId, g.Key.LocationId, g.LongCount()))
            .ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task<HrFilters> FiltersAsync(Guid? companyId, DateOnly asOf, CancellationToken ct)
    {
        var resolved = await ResolveAsync(HrReportCodes.EmployeeMaster, new HrReportQuery { CompanyId = companyId, AsOf = asOf }, ct).ConfigureAwait(false);
        return resolved.Value ?? throw new InvalidOperationException("The executive filter has no field a report can refuse.");
    }
}
