using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// The compliance risk dashboard (slice S1.75c item 8; FR-HRM-CPL-03): minimum-wage breaches, missing statutory ids and missing registrations as the payroll validation of each pay group's latest
/// run raised them, expired contracts and overdue filings. It reads facts other services already decided and adds nothing of its own: no rule, rate or deadline is here (AS-4). Every category asks
/// the permission and data scope of the data behind it; one the caller may not read is "not available", never a count of zero. Amounts are never shown. Read only: no table, no log row beyond the
/// request itself (an employee number is not a sensitive field).
/// </summary>
internal sealed class ComplianceRiskService(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    EmploymentApplier applier) : IComplianceRiskService
{
    private const int MostListed = 50;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> RiskAsync(Guid? companyId, int listed, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.RiskRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var take = Math.Clamp(listed <= 0 ? 10 : listed, 1, MostListed);
        var categories = new List<object>();

        // The three flag categories: the latest non-cancelled regular run of each pay group.
        var flagItems = await FlagCategoriesAsync(companyId, take, cancellationToken).ConfigureAwait(false);
        foreach (var category in new[] { ComplianceRiskRules.MinimumWage, ComplianceRiskRules.MissingStatutoryId, ComplianceRiskRules.MissingRegistration })
        {
            categories.Add(flagItems.TryGetValue(category, out var c) ? c : NotAvailable(category));
        }

        categories.Add(await ExpiredContractsAsync(companyId, take, cancellationToken).ConfigureAwait(false));
        categories.Add(await OverdueFilingsAsync(companyId, take, cancellationToken).ConfigureAwait(false));
        return new PeopleResult(PeopleOutcome.Done, Body: new { categories });
    }

    private static object NotAvailable(string category) => new { code = category, available = false, count = (int?)null, items = Array.Empty<object>() };

    private async Task<Dictionary<string, object>> FlagCategoriesAsync(Guid? companyId, int take, CancellationToken ct)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!await permissions.HasPermissionAsync(PayRunPermissions.RunsRead, ct).ConfigureAwait(false))
        {
            return result;
        }

        var runs = db.Set<PayRun>().AsNoTracking().Where(r => r.Kind == "regular" && r.Status != "cancelled");
        if (companyId is { } company)
        {
            runs = runs.Where(r => r.CompanyId == company);
        }

        var all = await runs.Select(r => new { r.Id, r.PayGroupId, r.CompanyId, r.Status, r.CreatedAt }).ToListAsync(ct).ConfigureAwait(false);
        var newest = all.GroupBy(r => r.PayGroupId).Select(g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First()).ToList();
        var latest = newest.Select(r => r.Id).ToList();

        // G6 (R-3287): a count of zero is only good news when the check is set up and a run was validated. Runs the caller may not read are not counted.
        var mine = (await (await scope.ApplyActionAsync(db.Set<PayRun>().AsNoTracking().Where(r => latest.Contains(r.Id)), PayRunAccess.Scope, PayRunPermissions.RunsRead, Source, ct).ConfigureAwait(false))
            .Select(r => new { r.Id, r.CompanyId, r.Status, r.StageLog }).ToListAsync(ct).ConfigureAwait(false)).ToList();
        var notValidated = mine.Count(r => !ComplianceRiskRules.Validated(r.Status, r.StageLog.RootElement.EnumerateArray().Select(e => e.GetProperty("stage").GetString()!)));
        var (companies, wageOff, taxIds) = (0, new List<Guid>(), true);
        foreach (var inView in companyId is { } one ? [one] : mine.Select(r => r.CompanyId).Distinct().ToList())
        {
            var context = new SettingContext(inView, null);
            companies++;
            if ((await settings.GetAsync(HrmSettingKeys.HrmPayMinimumWageCheck, context, ct).ConfigureAwait(false)).Value is not { ValueKind: JsonValueKind.String } check || check.GetString() is null or "" or "off")
            {
                wageOff.Add(inView); // R-3498: named, so nobody takes the count of the others for theirs
            }

            taxIds &= (await settings.GetAsync(HrmSettingKeys.HrmPayTaxIdKinds, context, ct).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.Array } kinds && kinds.GetArrayLength() > 0;
        }

        var people = await scope.ApplyActionAsync(db.Set<PayRunEmployee>().AsNoTracking().Where(e => latest.Contains(e.PayRunId) && e.Status != "excluded" && e.ValidationFlags.Length > 0), PayRunEmployeeAccess.Scope, PayRunPermissions.RunsRead, Source, ct).ConfigureAwait(false);
        var rows = await people.Select(e => new { e.EmploymentId, e.PayRunId, e.ValidationFlags }).ToListAsync(ct).ConfigureAwait(false);
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => rows.Select(r => r.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);

        foreach (var category in new[] { ComplianceRiskRules.MinimumWage, ComplianceRiskRules.MissingStatutoryId, ComplianceRiskRules.MissingRegistration })
        {
            var hit = rows.Where(r => ComplianceRiskRules.CategoriesOf(r.ValidationFlags).Contains(category)).ToList();
            result[category] = new
            {
                code = category,
                available = true,
                count = (int?)hit.Count,
                reason = ComplianceRiskRules.WhyUncertain(category, mine.Count == 0 ? 0 : companies, mine.Count == 0 ? 0 : wageOff.Count, taxIds, mine.Count, notValidated),
                payGroups = mine.Count,
                uncheckedPayGroups = notValidated,
                notSetUpCompanies = category == ComplianceRiskRules.MinimumWage && mine.Count > 0 && wageOff.Count < companies ? wageOff : [],
                items = hit.OrderBy(r => numbers.GetValueOrDefault(r.EmploymentId), StringComparer.Ordinal).Take(take)
                    .Select(r => new { employmentId = r.EmploymentId, employeeNo = numbers.GetValueOrDefault(r.EmploymentId), payRunId = r.PayRunId, flags = r.ValidationFlags.Select(ComplianceRiskRules.Bare).Where(f => ComplianceRiskRules.FlagsOf(category).Contains(f)).Distinct().ToArray() }).ToList(),
            };
        }

        return result;
    }

    private async Task<object> ExpiredContractsAsync(Guid? companyId, int take, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync("hrm.employments.read", ct).ConfigureAwait(false))
        {
            return NotAvailable(ComplianceRiskRules.ExpiredContract);
        }

        var query = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => e.ExpectedEndDate != null && (e.Status == "active" || e.Status == "on_notice")), EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (companyId is { } company)
        {
            query = query.Where(e => e.CompanyId == company);
        }

        var rows = await query.Select(e => new { e.Id, e.CompanyId, e.EmployeeNo, e.Status, e.ExpectedEndDate }).ToListAsync(ct).ConfigureAwait(false);
        var today = new Dictionary<Guid, DateOnly>();
        foreach (var id in rows.Select(r => r.CompanyId).Distinct())
        {
            today[id] = await applier.TodayAsync(id, clock.UtcNow, ct).ConfigureAwait(false);
        }

        var expired = rows.Where(r => ComplianceRiskRules.ContractExpired(r.ExpectedEndDate, r.Status, today[r.CompanyId])).OrderBy(r => r.ExpectedEndDate).ThenBy(r => r.EmployeeNo, StringComparer.Ordinal).ToList();
        return new
        {
            code = ComplianceRiskRules.ExpiredContract,
            available = true,
            count = (int?)expired.Count,
            items = expired.Take(take).Select(r => new { employmentId = r.Id, employeeNo = r.EmployeeNo, endedOn = r.ExpectedEndDate }).ToList(),
        };
    }

    private async Task<object> OverdueFilingsAsync(Guid? companyId, int take, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TasksRead, ct).ConfigureAwait(false))
        {
            return NotAvailable(ComplianceRiskRules.OverdueFiling);
        }

        var query = await scope.ApplyAsync(db.Set<ComplianceTask>().AsNoTracking().Where(t => t.Status == ComplianceStatuses.Upcoming || t.Status == ComplianceStatuses.Due || t.Status == ComplianceStatuses.Overdue), ComplianceTaskAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (companyId is { } company)
        {
            query = query.Where(t => t.CompanyId == company);
        }

        var rows = await query.Select(t => new { t.Id, t.CompanyId, t.ObligationId, t.PeriodLabel, t.DueDate }).ToListAsync(ct).ConfigureAwait(false);
        var today = new Dictionary<Guid, DateOnly>();
        foreach (var id in rows.Select(r => r.CompanyId).Distinct())
        {
            today[id] = await applier.TodayAsync(id, clock.UtcNow, ct).ConfigureAwait(false);
        }

        var late = rows.Where(r => ComplianceRiskRules.DaysOverdue(r.DueDate, today[r.CompanyId]) > 0).OrderBy(r => r.DueDate).ThenBy(r => r.Id).ToList();
        return new
        {
            code = ComplianceRiskRules.OverdueFiling,
            available = true,
            count = (int?)late.Count,
            items = late.Take(take).Select(r => new { taskId = r.Id, obligationId = r.ObligationId, period = r.PeriodLabel, dueDate = r.DueDate, daysOverdue = ComplianceRiskRules.DaysOverdue(r.DueDate, today[r.CompanyId]) }).ToList(),
        };
    }
}
