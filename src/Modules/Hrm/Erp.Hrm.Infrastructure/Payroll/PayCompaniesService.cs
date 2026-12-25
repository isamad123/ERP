using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Reads the overview of every company's payroll (slice S1.75b, R-2069). The caller needs <c>hrm.pay_runs.read</c>; a company outside the scope of that permission is neither shown nor
/// counted. Payments and journals are shown only with their own read permission, and a run's totals only with the salary class on results in that company. Nothing is added up over
/// companies: each company keeps its own runs, its own journal (FR-XM-27) and its own currency.
/// </summary>
internal sealed class PayCompaniesService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, EmploymentApplier applier, IClock clock, IJournalExports journals)
    : IPayCompaniesService
{
    /// <summary>The most pay groups one answer holds; more are said, never silently left out.</summary>
    public const int GroupLimit = 200;

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> OverviewAsync(DateOnly? day, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.RunsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var companies = new List<Guid>();
        foreach (var id in await db.Set<PayGroup>().AsNoTracking().Where(g => g.IsActive && !g.IsDeleted).Select(g => g.CompanyId).Distinct().OrderBy(id => id).ToListAsync(ct).ConfigureAwait(false))
        {
            if (await scope.AllowsAsync(new PayRun { CompanyId = id }, PayRunAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            {
                companies.Add(id);
            }
        }

        var groups = await db.Set<PayGroup>().AsNoTracking().Where(g => companies.Contains(g.CompanyId) && g.IsActive && !g.IsDeleted).OrderBy(g => g.CompanyId).ThenBy(g => g.Code)
            .Take(GroupLimit + 1).ToListAsync(ct).ConfigureAwait(false);
        var more = groups.Count > GroupLimit;
        groups = [.. groups.Take(GroupLimit)];
        var seesPayments = await permissions.HasPermissionAsync("hrm.payment_batches.read", ct).ConfigureAwait(false);
        var seesJournals = await permissions.HasPermissionAsync(JournalPermissions.Read, ct).ConfigureAwait(false);
        var days = new Dictionary<Guid, DateOnly>();
        var amounts = new Dictionary<Guid, bool>();
        foreach (var company in groups.Select(g => g.CompanyId).Distinct())
        {
            days[company] = day ?? await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
            amounts[company] = (await fields.ForAsync(PayResultAccess.Fields, "read", company, ct).ConfigureAwait(false)).Of("net") >= FieldAccessLevel.ReadOnly;
        }

        var groupIds = groups.Select(g => g.Id).ToList();
        var (first, last) = days.Count == 0 ? (DateOnly.MinValue, DateOnly.MinValue) : (days.Values.Min(), days.Values.Max());
        var periods = (await db.Set<PayPeriod>().AsNoTracking().Where(p => groupIds.Contains(p.PayGroupId) && p.StartDate <= last && p.EndDate >= first).ToListAsync(ct).ConfigureAwait(false))
            .Where(p => p.StartDate <= days[p.CompanyId] && p.EndDate >= days[p.CompanyId]).ToDictionary(p => p.PayGroupId);
        var periodIds = periods.Values.Select(p => p.Id).ToList();
        var runs = await db.Set<PayRun>().AsNoTracking().Where(r => periodIds.Contains(r.PayPeriodId) && r.Status != "cancelled").OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.CompanyId, r.PayPeriodId, r.RunNo, r.Kind, r.Status, r.CurrencyCode, r.EmployeeCount, r.TotalGross, r.TotalNet, r.TotalEmployer }).ToListAsync(ct).ConfigureAwait(false);
        var runIds = runs.Select(r => r.Id).ToList();
        var problems = (await db.Set<PayRunEmployee>().AsNoTracking().Where(e => runIds.Contains(e.PayRunId) && e.Status != "excluded" && e.ValidationFlags.Length > 0)
                .Select(e => new { e.PayRunId, e.ValidationFlags }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(e => e.PayRunId).ToDictionary(g => g.Key, g => (Blocking: g.Count(e => PayFlags.Open(e.ValidationFlags).Any(PayFlags.Stops)), Warnings: g.Count(e => PayFlags.Open(e.ValidationFlags).Any(PayFlags.IsWarning))));
        var incomplete = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => runIds.Contains(e.PayRunId) && e.Status == "error").GroupBy(e => e.PayRunId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct).ConfigureAwait(false);
        var batches = !seesPayments ? null
            : (await db.Set<PaymentBatch>().AsNoTracking().Where(b => b.PayRunId != null && runIds.Contains(b.PayRunId.Value) && b.Status != "cancelled")
                .Select(b => new { Run = b.PayRunId!.Value, b.Status }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(b => b.Run, b => b.Status);

        var rows = new List<object>();
        foreach (var group in groups)
        {
            var period = periods.GetValueOrDefault(group.Id);
            List<string> missing = [];
            if (period is not null)
            {
                var needed = await PayPeriodRateApplier.NeededAsync(db, period, group, ct).ConfigureAwait(false);
                if (needed.Count > 0)
                {
                    var live = await db.Set<PayPeriodRate>().AsNoTracking().Where(r => r.PayPeriodId == period.Id && r.SupersededAt == null).Select(r => r.FromCurrency).ToListAsync(ct).ConfigureAwait(false);
                    missing = [.. needed.Except(live, StringComparer.Ordinal)];
                }
            }

            var own = new List<object>();
            foreach (var r in runs.Where(r => period is not null && r.PayPeriodId == period.Id))
            {
                var flags = problems.GetValueOrDefault(r.Id);
                object? journal = null;
                if (seesJournals && Final.Contains(r.Status))
                {
                    var events = (await journals.EventsOfAsync(r.CompanyId, JournalCodesHrm.SourceModule, r.Id, ct).ConfigureAwait(false)).Where(e => !e.Superseded && e.FactCount > 0).ToList();
                    journal = new { waiting = events.Count(e => e.ExportId is null), exported = events.Count(e => e.ExportId is not null) };
                }

                own.Add(new
                {
                    id = r.Id, runNo = r.RunNo, kind = r.Kind, status = r.Status, currencyCode = r.CurrencyCode, employees = r.EmployeeCount,
                    incomplete = incomplete.GetValueOrDefault(r.Id), blocking = flags.Blocking, warnings = flags.Warnings,
                    payments = batches is null ? null : new { batches = batches[r.Id].Count(), paid = batches[r.Id].Count(s => s == "paid") },
                    journal,
                    totals = amounts[r.CompanyId] ? new { gross = r.TotalGross, net = r.TotalNet, employer = r.TotalEmployer } : null,
                });
            }

            rows.Add(new
            {
                companyId = group.CompanyId, payGroupId = group.Id, code = group.Code, nameI18n = group.NameI18n.RootElement.Clone(), currencyCode = group.CurrencyCode, day = days[group.CompanyId],
                period = period is null ? null : new { id = period.Id, startDate = period.StartDate, endDate = period.EndDate, cutOffDate = period.CutOffDate, paymentDate = period.PaymentDate, status = period.Status },
                missingRates = missing, runs = own,
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companies = companies.Count, more, items = rows });
    }
}
