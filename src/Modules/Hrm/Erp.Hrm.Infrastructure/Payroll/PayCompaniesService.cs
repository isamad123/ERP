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
/// counted. Payments and journals are shown only for a company the caller's own read permission of each covers (review M1), and a run's totals only with the salary class on every result of
/// that company (review L1: the right to read one's own payslip never opens them), which the access log records. Nothing is added up over companies: each company keeps its own runs, its own journal (FR-XM-27) and its own currency.
/// </summary>
internal sealed class PayCompaniesService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, EmploymentApplier applier, IClock clock, IJournalExports journals, ISensitiveAccessLog accessLog)
    : IPayCompaniesService
{
    /// <summary>The most pay groups one answer holds; more are said, never silently left out.</summary>
    public const int GroupLimit = 200;

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The journal permission is not a table's own, so its scope is asked for by its own name over the company of the run.</summary>
    private static readonly ScopeTarget<PayRun> JournalScope = new("hrm.pay.journal", PayRunAccess.Scope.Locators, PayRunAccess.Scope.Attributes);

    private DbContextScopeSource Source => new(db);

    private sealed record FlagCount(Guid RunId, int Blocking, int Warnings);

    /// <summary>How many employees of each run have an open flag that stops it, and an open warning, counted by the database (<see cref="PayFlags.Open"/>: a blocking flag is never accepted).</summary>
    private Task<List<FlagCount>> FlagsAsync(List<Guid> runIds, CancellationToken ct)
    {
        string[] blocking = [.. PayFlags.Blocking], approvals = [.. PayFlags.Approvals], warnings = [.. PayFlags.Warnings];
        var ids = runIds.ToArray();
        return db.Database.SqlQuery<FlagCount>($"""
            select e.pay_run_id as "RunId",
                   (count(*) filter (where e.validation_flags && {blocking}
                                        or exists (select 1 from unnest(e.validation_flags) f where f = any({approvals}) and not ({PayFlags.AcceptedPrefix} || f) = any(e.validation_flags))))::int as "Blocking",
                   (count(*) filter (where exists (select 1 from unnest(e.validation_flags) f where f = any({warnings}) and not ({PayFlags.AcceptedPrefix} || f) = any(e.validation_flags))))::int as "Warnings"
              from hrm.pay_run_employees e
             where e.pay_run_id = any({ids}) and e.status <> 'excluded' and cardinality(e.validation_flags) > 0
             group by e.pay_run_id
            """).ToListAsync(ct);
    }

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
        var seesPayments = new HashSet<Guid>();
        var seesJournals = new HashSet<Guid>();
        var days = new Dictionary<Guid, DateOnly>();
        var amounts = new Dictionary<Guid, bool>();
        foreach (var company in groups.Select(g => g.CompanyId).Distinct())
        {
            days[company] = day ?? await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
            amounts[company] = (await fields.ForEveryRowAsync(PayResultAccess.Fields, true, "read", company, ct).ConfigureAwait(false)).Of("net") >= FieldAccessLevel.ReadOnly;
            if (await scope.AllowsAsync(new PaymentBatch { CompanyId = company }, PaymentBatchAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            {
                seesPayments.Add(company);
            }

            if (await scope.AllowsAsync(new PayRun { CompanyId = company }, JournalScope, "read", Source, ct).ConfigureAwait(false))
            {
                seesJournals.Add(company);
            }
        }

        var groupIds = groups.Select(g => g.Id).ToList();
        var (first, last) = days.Count == 0 ? (DateOnly.MinValue, DateOnly.MinValue) : (days.Values.Min(), days.Values.Max());
        var periods = (await db.Set<PayPeriod>().AsNoTracking().Where(p => groupIds.Contains(p.PayGroupId) && p.StartDate <= last && p.EndDate >= first).ToListAsync(ct).ConfigureAwait(false))
            .Where(p => p.StartDate <= days[p.CompanyId] && p.EndDate >= days[p.CompanyId]).ToDictionary(p => p.PayGroupId);
        var periodIds = periods.Values.Select(p => p.Id).ToList();
        var runs = await db.Set<PayRun>().AsNoTracking().Where(r => periodIds.Contains(r.PayPeriodId) && r.Status != "cancelled").OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.CompanyId, r.PayPeriodId, r.RunNo, r.Kind, r.Status, r.CurrencyCode, r.EmployeeCount, r.TotalGross, r.TotalNet, r.TotalEmployer }).ToListAsync(ct).ConfigureAwait(false);
        var runIds = runs.Select(r => r.Id).ToList();
        var problems = (await FlagsAsync(runIds, ct).ConfigureAwait(false)).ToDictionary(f => f.RunId);
        var incomplete = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => runIds.Contains(e.PayRunId) && e.Status == "error").GroupBy(e => e.PayRunId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct).ConfigureAwait(false);
        var paidRuns = runs.Where(r => seesPayments.Contains(r.CompanyId)).Select(r => r.Id).ToList();
        var batches = (await db.Set<PaymentBatch>().AsNoTracking().Where(b => b.PayRunId != null && paidRuns.Contains(b.PayRunId.Value) && b.Status != "cancelled")
            .Select(b => new { Run = b.PayRunId!.Value, b.Status }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(b => b.Run, b => b.Status);
        var journalRuns = runs.Where(r => seesJournals.Contains(r.CompanyId) && Final.Contains(r.Status)).Select(r => r.Id).ToList();
        var states = (await journals.StatesAsync(seesJournals, JournalCodesHrm.SourceModule, journalRuns, ct).ConfigureAwait(false)).ToDictionary(s => s.SourceId);
        var needed = await PayPeriodRateApplier.NeededAsync(db, periodIds, ct).ConfigureAwait(false);
        var rated = needed.Keys.ToList();
        var live = (rated.Count == 0 ? [] : await db.Set<PayPeriodRate>().AsNoTracking().Where(r => rated.Contains(r.PayPeriodId) && r.SupersededAt == null).Select(r => new { r.PayPeriodId, r.FromCurrency })
            .ToListAsync(ct).ConfigureAwait(false)).ToLookup(r => r.PayPeriodId, r => r.FromCurrency);

        var rows = new List<object>();
        foreach (var group in groups)
        {
            var period = periods.GetValueOrDefault(group.Id);
            List<string> missing = period is not null && needed.TryGetValue(period.Id, out var codes) ? [.. codes.Except(live[period.Id], StringComparer.Ordinal)] : [];
            var own = new List<object>();
            foreach (var r in runs.Where(r => period is not null && r.PayPeriodId == period.Id))
            {
                var flags = problems.GetValueOrDefault(r.Id);
                var state = states.GetValueOrDefault(r.Id);
                var journal = seesJournals.Contains(r.CompanyId) && Final.Contains(r.Status) ? new { waiting = state?.Waiting ?? 0, exported = state?.Exported ?? 0 } : null;

                own.Add(new
                {
                    id = r.Id, runNo = r.RunNo, kind = r.Kind, status = r.Status, currencyCode = r.CurrencyCode, employees = r.EmployeeCount,
                    incomplete = incomplete.GetValueOrDefault(r.Id), blocking = flags?.Blocking ?? 0, warnings = flags?.Warnings ?? 0,
                    payments = !seesPayments.Contains(r.CompanyId) ? null : new { batches = batches[r.Id].Count(), paid = batches[r.Id].Count(s => s == "paid") },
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

        var shown = runs.Count(r => amounts[r.CompanyId]);
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.pay_runs", null, ["total_gross", "total_net", "total_employer"], "view", shown, ct).ConfigureAwait(false); // review L2 (GHR-06)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companies = companies.Count, more, items = rows });
    }
}
