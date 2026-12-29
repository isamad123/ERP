using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Payments;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// The payroll reports of a run (slice S1.40b Build item 10; FR-HRM-PAY-29, GHR-06): the register, component summary, bank advice, department and cost-centre costing, employer cost, headcount-to-payroll
/// reconciliation, tax summary and statutory summary, all read views of results that already exist. Needs <c>hrm.pay_reports.read</c>; the rows are the results in the caller's data scope whose amounts the
/// caller may read (salary class); a row that field security hides is not shown and is counted in <c>hiddenRows</c>, so totals are never the totals of a part passed off as the whole. An answer that shows
/// amounts is written to the access log. The same report is an exportable list for the export engine (type <c>hrm.rpt_pay_&lt;code&gt;</c>).
/// </summary>
internal sealed class PayrollReportService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IFieldEncryptorProvider keys) : IPayrollReportService
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            reports = PayrollReportCodes.All.Select(c => new { code = c, exportType = PayrollReportCodes.ExportType(c), columns = PayrollReportRules.ColumnsOf(c)!.Select(x => new { x.JsonName, x.FieldClass }) }),
        });
    }

    public async Task<PeopleResult> RunAsync(string code, Guid runId, int limit, int offset, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!PayrollReportCodes.All.Contains(code))
        {
            return PeopleResult.NotFound;
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayslipPermissions.ReportsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var take = Math.Clamp(limit, 1, 1000);
        var report = await BuildAsync(code, run, Math.Max(0, offset), take, withTotals: true, cancellationToken).ConfigureAwait(false);
        var page = report.Body.Rows;
        if (page.Count > 0 && report.Body.Columns.Any(c => c.FieldClass == "salary"))
        {
            await accessLog.RecordAsync("hrm.pay_results", run.Id, [.. report.Body.Columns.Where(c => c.FieldClass == "salary").Select(c => c.Key)], "view", page.Count, cancellationToken).ConfigureAwait(false); // before the answer leaves (GHR-06)
        }

        if (report.AccountTitles > 0)
        {
            await accessLog.RecordAsync("hrm.payment_lines", run.Id, PaymentBatchService.TitleField, "view", report.AccountTitles, cancellationToken).ConfigureAwait(false); // the bank advice names account holders (review S1.84 L4)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code, runId = run.Id, runNo = run.RunNo, runStatus = run.Status, currencyCode = run.CurrencyCode, columns = report.Body.Columns.Select(c => new { c.JsonName, c.FieldClass }),
            rows = page, total = report.Total, totals = report.Body.Totals, hiddenRows = report.Hidden,
        });
    }

    /// <summary>One page of a report for the export engine (the caller is whoever the host says, so the same rules apply); null when the caller may not read it.</summary>
    internal async Task<(IReadOnlyList<Dictionary<string, object?>> Rows, int? Next)?> ReadRowsAsync(string code, Guid runId, int offset, int limit, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, ct).ConfigureAwait(false) || !PayrollReportCodes.All.Contains(code))
        {
            return null;
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayslipPermissions.ReportsRead, Source, ct).ConfigureAwait(false))
        {
            return null;
        }

        var report = await BuildAsync(code, run, Math.Max(0, offset), Math.Max(1, limit), withTotals: false, ct).ConfigureAwait(false); // an export page needs no totals (review S1.52b finding 4)
        var page = report.Body.Rows;
        if (page.Count > 0 && report.Body.Columns.Any(c => c.FieldClass == "salary"))
        {
            await accessLog.RecordAsync("hrm.pay_results", run.Id, [.. report.Body.Columns.Where(c => c.FieldClass == "salary").Select(c => c.Key)], "export", page.Count, ct).ConfigureAwait(false);
        }

        if (report.AccountTitles > 0)
        {
            await accessLog.RecordAsync("hrm.payment_lines", run.Id, PaymentBatchService.TitleField, "export", report.AccountTitles, ct).ConfigureAwait(false); // the bank advice names account holders (review S1.84 L4)
        }

        return (page, offset + page.Count < report.Total ? offset + page.Count : null);
    }

    /// <summary>A report's page of rows, the number of rows of the whole report, its totals and the results the salary class hides.</summary>
    private sealed record Built(PayrollReportBody Body, int Total, int Hidden, int AccountTitles = 0);

    /// <summary>
    /// One page of a report and its totals (S1.52b, CR-130 b; R-525: the reports built the whole run in memory for every page, 11 to 15 s at 50,000 employees). The results a
    /// report covers are the run's results in the caller's data scope whose net the caller may read (the salary class, field security); both rules are applied in the
    /// database, the rule of the salary class through <see cref="FieldAccessPlans.RowsWhere{T}"/>, which answers as resolving each row would. Totals are added up and
    /// rows are paged in the database, in the order the reports always had (employee number in ordinal order, then the row's key).
    /// </summary>
    private async Task<Built> BuildAsync(string code, PayRun run, int offset, int limit, bool withTotals, CancellationToken ct)
    {
        // One snapshot for the page, the counts and the totals (review S1.52b finding 3: a run recalculated between the statements must not give a total of one moment
        // and rows of another). Read only; the access log is written after it.
        if (db.Database.CurrentTransaction is not null)
        {
            return await BuildInAsync(code, run, offset, limit, withTotals, ct).ConfigureAwait(false);
        }

        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("set transaction read only", ct).ConfigureAwait(false);
        var built = await BuildInAsync(code, run, offset, limit, withTotals, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return built;
    }

    private async Task<Built> BuildInAsync(string code, PayRun run, int offset, int limit, bool withTotals, CancellationToken ct)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var scoped = await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var canRead = plan.RowsWhere("net", FieldAccessLevel.ReadOnly);
        var visible = scoped.Where(canRead);
        var shownFlag = Expression.Lambda<Func<PayResult, int>>(Expression.Condition(canRead.Body, Expression.Constant(1), Expression.Constant(0)), canRead.Parameters);
        var counts = await scoped.Select(shownFlag).GroupBy(_ => 1).Select(g => new { All = g.Count(), Visible = g.Sum(x => x) }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var hidden = counts is null ? 0 : counts.All - counts.Visible;
        var shown = counts?.Visible ?? 0;

        switch (code)
        {
            case PayrollReportCodes.Register:
            {
                var page = await ResultPageAsync(visible, period, offset, limit, ct).ConfigureAwait(false);
                var units = await UnitNamesAsync([.. page.Select(r => r.UnitId).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
                return new Built(PayrollReportRules.Register(page, (withTotals ? await TotalsAsync(visible, period, previousTax: false, employer: false, ct).ConfigureAwait(false) : ReportResultTotals.None), u => u is { } id ? units.GetValueOrDefault(id) : null), shown, hidden);
            }

            case PayrollReportCodes.EmployerCost:
            {
                var page = await ResultPageAsync(visible, period, offset, limit, ct).ConfigureAwait(false);
                var ids = page.Select(r => r.ResultId).ToList();
                var employer = await (from l in db.Set<PayResultLine>().AsNoTracking()
                                      join r in visible on l.ResultId equals r.Id
                                      join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                                      where c.Kind == "employer_contribution" && ids.Contains(r.Id)
                                      group l.Amount by l.ResultId into g
                                      select new { g.Key, Amount = g.Sum() }).ToDictionaryAsync(x => x.Key, x => x.Amount, ct).ConfigureAwait(false);
                return new Built(PayrollReportRules.EmployerCost(page, (withTotals ? await TotalsAsync(visible, period, previousTax: false, employer: true, ct).ConfigureAwait(false) : ReportResultTotals.None), employer), shown, hidden);
            }

            case PayrollReportCodes.TaxSummary:
            {
                var page = await ResultPageAsync(visible, period, offset, limit, ct).ConfigureAwait(false);
                return new Built(PayrollReportRules.TaxSummary(page, (withTotals ? await TotalsAsync(visible, period, previousTax: true, employer: false, ct).ConfigureAwait(false) : ReportResultTotals.None)), shown, hidden);
            }

            case PayrollReportCodes.HeadcountReconciliation:
                return await HeadcountAsync(run, scoped, visible, offset, limit, hidden, ct).ConfigureAwait(false);

            case PayrollReportCodes.BankAdvice:
                return await BankAdviceAsync(run, visible, offset, limit, hidden, ct).ConfigureAwait(false);

            case PayrollReportCodes.ComponentSummary:
            case PayrollReportCodes.StatutorySummary:
            {
                var sums = await ComponentSumsAsync(visible, period, ct).ConfigureAwait(false);
                var body = code == PayrollReportCodes.ComponentSummary ? PayrollReportRules.ComponentSummary(sums) : PayrollReportRules.StatutorySummary(sums);
                return Paged(body, offset, limit, hidden);
            }

            default:
                return Paged(await CostingAsync(visible, code == PayrollReportCodes.CostCentreCosting, ct).ConfigureAwait(false), offset, limit, hidden);
        }
    }

    /// <summary>A report whose rows are few (one per component or allocation): every row is made, one page is answered.</summary>
    private static Built Paged(PayrollReportBody body, int offset, int limit, int hidden) =>
        new(body with { Rows = [.. body.Rows.Skip(offset).Take(limit)] }, body.Rows.Count, hidden);

    /// <summary>One page of results in employee-number order (ordinal, as the reports always sorted), with names, the unit of the period's last day and the previous tax to date.</summary>
    private async Task<IReadOnlyList<ReportResult>> ResultPageAsync(IQueryable<PayResult> visible, PayPeriod period, int offset, int limit, CancellationToken ct)
    {
        var rows = await (from r in visible
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          orderby EF.Functions.Collate(e.EmployeeNo, "C"), r.Id
                          select new
                          {
                              r.Id, r.EmploymentId, e.EmployeeNo, p.FirstName, p.MiddleName, p.LastName, r.TaxYear, r.PaidDays, r.Gross, r.Deductions, r.Net, r.EmployerCost, r.TaxableIncomeYtd, r.TaxYtd,
                          }).Skip(offset).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var assignments = (await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => employmentIds.Contains(a.EmploymentId) && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo >= period.EndDate)).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.ValidFrom).First().OrgUnitId);
        var years = rows.Select(r => r.TaxYear).Distinct().ToList();
        var order = await Stages.RunLocks.OrderAsync(db, period.CompanyId, period.TaxYear, period.StartDate, ct).ConfigureAwait(false);
        var previous = (await PreviousTaxQuery(period, order).Where(x => employmentIds.Contains(x.EmploymentId) && years.Contains(x.TaxYear)).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(x => (x.EmploymentId, x.TaxYear)).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartDate).ThenByDescending(x => x.LockOrder).First().TaxYtd);
        return [.. rows.Select(r => new ReportResult(r.Id, r.EmploymentId, r.EmployeeNo, string.Join(' ', new[] { r.FirstName, r.MiddleName, r.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))),
            assignments.TryGetValue(r.EmploymentId, out var unit) ? unit : null, r.TaxYear, r.PaidDays, r.Gross, r.Deductions, r.Net, r.EmployerCost, r.TaxableIncomeYtd, r.TaxYtd,
            previous.GetValueOrDefault((r.EmploymentId, r.TaxYear))))];
    }

    private sealed class PreviousTax
    {
        public int LockOrder { get; init; }

        public Guid EmploymentId { get; init; }

        public int TaxYear { get; init; }

        public DateOnly StartDate { get; init; }

        public decimal TaxYtd { get; init; }
    }

    /// <summary>The results of final runs (locked or later) of periods before this one: an employee's latest of the tax year (of its month the one whose run was locked last, as <see cref="PayslipRules.Ytd"/> takes it: R-2149) is the previous
    /// tax to date. A reversed result paid nothing.</summary>
    private IQueryable<PreviousTax> PreviousTaxQuery(PayPeriod period, List<Guid> order) =>
        from r in db.Set<PayResult>().AsNoTracking()
        join run2 in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run2.Id
        join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
        where p.StartDate < period.StartDate && Final.Contains(run2.Status) && !PayRunKinds.NotIncome.Contains(run2.Kind) // S1.62b: a held-salary release passes on a result already counted; S1.82a: an early payment is no tax result
              && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
        select new PreviousTax { LockOrder = order.IndexOf(r.PayRunId), EmploymentId = r.EmploymentId, TaxYear = r.TaxYear, StartDate = p.StartDate, TaxYtd = r.TaxYtd };

    /// <summary>The totals of every result in <paramref name="visible"/>, with the previous tax to date and the employer contributions only when the report shows them.</summary>
    private async Task<ReportResultTotals> TotalsAsync(IQueryable<PayResult> visible, PayPeriod period, bool previousTax, bool employer, CancellationToken ct)
    {
        var sums = await visible.GroupBy(_ => 1).Select(g => new
        {
            Employees = g.Count(), Gross = g.Sum(r => r.Gross), Deductions = g.Sum(r => r.Deductions), Net = g.Sum(r => r.Net), EmployerCost = g.Sum(r => r.EmployerCost),
            Taxable = g.Sum(r => r.TaxableIncomeYtd), Tax = g.Sum(r => r.TaxYtd),
        }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (sums is null)
        {
            return ReportResultTotals.None;
        }

        var before = 0m;
        if (previousTax)
        {
            // Each result's latest earlier final result of the same employee and tax year (one index read per result, in the database).
            var order = await Stages.RunLocks.OrderAsync(db, period.CompanyId, period.TaxYear, period.StartDate, ct).ConfigureAwait(false);
            var earlier = PreviousTaxQuery(period, order);
            before = await visible.SumAsync(r => earlier.Where(x => x.EmploymentId == r.EmploymentId && x.TaxYear == r.TaxYear)
                .OrderByDescending(x => x.StartDate).ThenByDescending(x => x.LockOrder).Select(x => (decimal?)x.TaxYtd).FirstOrDefault() ?? 0m, ct).ConfigureAwait(false);
        }

        var contributions = 0m;
        if (employer)
        {
            contributions = await (from l in db.Set<PayResultLine>().AsNoTracking()
                                   join r in visible on l.ResultId equals r.Id
                                   join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                                   where c.Kind == "employer_contribution"
                                   select l.Amount).SumAsync(ct).ConfigureAwait(false);
        }

        return new ReportResultTotals(sums.Employees, sums.Gross, sums.Deductions, sums.Net, sums.EmployerCost, sums.Taxable, sums.Tax, before, contributions);
    }

    /// <summary>The lines of the covered results added up by component, with the component's code, name, kind and the statutory flag and tax treatment of its version at the period's end.</summary>
    private async Task<IReadOnlyList<ReportComponentSum>> ComponentSumsAsync(IQueryable<PayResult> visible, PayPeriod period, CancellationToken ct)
    {
        var sums = await (from l in db.Set<PayResultLine>().AsNoTracking()
                          join r in visible on l.ResultId equals r.Id
                          group l by l.ComponentId into g
                          select new { ComponentId = g.Key, Employees = g.Select(x => x.ResultId).Distinct().Count(), Amount = g.Sum(x => x.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        var ids = sums.Select(x => x.ComponentId).ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var versions = await VersionsAsync(ids, period, ct).ConfigureAwait(false);
        return [.. sums.Select(x =>
        {
            var c = components[x.ComponentId];
            var v = versions.GetValueOrDefault(x.ComponentId);
            return new ReportComponentSum(x.ComponentId, c.Code, Name(c.NameI18n), c.Kind, Statutory(v), v?.TaxTreatment, x.Employees, x.Amount);
        })];
    }

    private async Task<Dictionary<Guid, PayComponentVersion>> VersionsAsync(List<Guid> componentIds, PayPeriod period, CancellationToken ct) =>
        (await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= period.EndDate).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(v => v.ComponentId).ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.ValidFrom).First());

    private static bool Statutory(PayComponentVersion? v) =>
        v is not null && v.StatutoryFlags.RootElement.ValueKind == JsonValueKind.Object && v.StatutoryFlags.RootElement.TryGetProperty("statutory", out var s) && s.ValueKind == JsonValueKind.True;

    /// <summary>Earnings, reimbursements and employer contributions of the covered results added up by component and cost allocation in the database, then split by allocation.</summary>
    private async Task<PayrollReportBody> CostingAsync(IQueryable<PayResult> visible, bool byCostCentre, CancellationToken ct)
    {
        string[] costed = ["earning", "employer_contribution", "reimbursement"];
        var sums = await (from l in db.Set<PayResultLine>().AsNoTracking()
                          join r in visible on l.ResultId equals r.Id
                          join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                          where costed.Contains(c.Kind)
                          group l.Amount by new { l.ComponentId, c.Code, c.Kind, Allocation = HrmDbContext.AllocationKey(l.CostAllocation) } into g
                          select new { g.Key.ComponentId, g.Key.Code, g.Key.Kind, g.Key.Allocation, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var lines = sums.Select(x => new ReportLine(Guid.Empty, x.ComponentId, x.Code, string.Empty, x.Kind, false, null, x.Amount, x.Allocation)).ToList();
        var ids = lines.SelectMany(l => PayAllocationRules.SharesOf(l.Allocation)).Select(s => s.DepartmentId).OfType<Guid>().Distinct().ToList();
        var names = await UnitNamesAsync(ids, ct).ConfigureAwait(false);
        return PayrollReportRules.Costing(lines, byCostCentre, id => id is { } u ? names.GetValueOrDefault(u) : null);
    }

    /// <summary>The run employees in the caller's scope, a page of them (those not calculated first, then by employee number), and the counts over all of them.</summary>
    private async Task<Built> HeadcountAsync(PayRun run, IQueryable<PayResult> scoped, IQueryable<PayResult> visible, int offset, int limit, int hidden, CancellationToken ct)
    {
        var people = await scope.ApplyAsync(db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id), PayRunEmployeeAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var rows = from p in people
                   join e in db.Set<Employment>().AsNoTracking() on p.EmploymentId equals e.Id into numbers
                   from e in numbers.DefaultIfEmpty()
                   select new { p.Id, p.EmploymentId, EmployeeNo = e == null ? string.Empty : e.EmployeeNo, p.Status, p.ValidationFlags, HasResult = scoped.Any(r => r.EmploymentId == p.EmploymentId) };
        // G6 (R-3284): the report compares the staff with payroll, so whoever is employed and in no pay group comes first; the regular run of a month is the one that would have paid them.
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var everybody = run.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.Regular ? await OutsidePayGroups.AllAsync(db, run.CompanyId, period.StartDate, period.EndDate, run.Id, ct).ConfigureAwait(false) : [];
        var missing = everybody.Select(p => p.EmploymentId).ToList();
        var seen = missing.Count == 0 ? [] : (await (await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => missing.Contains(e.Id)), EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var outside = everybody.Where(p => seen.Contains(p.EmploymentId)).ToList();
        var first = outside.Skip(offset).Take(limit).ToList();
        var page = await rows.OrderBy(x => x.Status == "calculated" ? 1 : 0).ThenBy(x => EF.Functions.Collate(x.EmployeeNo, "C")).ThenBy(x => x.Id)
            .Skip(Math.Max(0, offset - outside.Count)).Take(limit - first.Count).ToListAsync(ct).ConfigureAwait(false);
        var byStatus = await people.GroupBy(p => p.Status).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, StringComparer.Ordinal, ct).ConfigureAwait(false);
        var withResult = await rows.CountAsync(x => x.HasResult, ct).ConfigureAwait(false);
        var nets = await visible.GroupBy(_ => 1).Select(g => new { Paid = g.Count(r => r.Net > 0m), NotPaid = g.Count(r => r.Net <= 0m) }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var totals = new ReportHeadcountTotals(byStatus.Values.Sum(), withResult, nets?.Paid ?? 0, nets?.NotPaid ?? 0, byStatus) { NotInPayGroup = run.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.Regular ? outside.Count : null };
        var body = PayrollReportRules.Headcount([.. first.Select(p => new ReportRunEmployee(p.EmploymentId, p.EmployeeNo, PayFlags.NotInPayGroup, false, p.Accepted ? [PayFlags.AcceptedPrefix + PayFlags.NotInPayGroup] : [])), .. page.Select(x => new ReportRunEmployee(x.EmploymentId, x.EmployeeNo, x.Status, x.HasResult, PayFlags.WithoutDetails(x.ValidationFlags)))], totals);
        return new Built(body, totals.InRun + outside.Count, hidden);
    }

    /// <summary>The payment lines of the run's live batches for the covered results: a page (batch, then line number) with the account masked, and the totals of every line.</summary>
    private async Task<Built> BankAdviceAsync(PayRun run, IQueryable<PayResult> visible, int offset, int limit, int hidden, CancellationToken ct)
    {
        var lines = from l in db.Set<PaymentLine>().AsNoTracking()
                    join b in db.Set<PaymentBatch>().AsNoTracking() on l.BatchId equals b.Id
                    join r in visible on l.ResultId equals r.Id
                    join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                    where b.PayRunId == run.Id && b.Status != "cancelled"
                    select new { Line = l, b.BatchNo, e.EmployeeNo };
        var page = await lines.OrderBy(x => EF.Functions.Collate(x.BatchNo ?? string.Empty, "C")).ThenBy(x => x.Line.LineNo == null ? 0 : 1).ThenBy(x => x.Line.LineNo).ThenBy(x => x.Line.Id) /* no line number first, as the in-memory order had it */
            .Skip(offset).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var modes = await lines.GroupBy(x => x.Line.PaymentMode).Select(g => new { g.Key, N = g.Count(), Amount = g.Sum(x => x.Line.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        var totals = new ReportPaymentTotals(modes.Sum(m => m.N), modes.Sum(m => m.Amount),
            modes.GroupBy(m => m.Key ?? string.Empty).ToDictionary(g => g.Key, g => g.Sum(m => m.Amount), StringComparer.Ordinal));
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        string? Masked(byte[]? iban, byte[]? number)
        {
            try
            {
                var plain = iban is not null ? Encoding.UTF8.GetString(enc.Decrypt(iban, PaymentBatchService.IbanPurpose)) : number is not null ? Encoding.UTF8.GetString(enc.Decrypt(number, PaymentBatchService.NumberPurpose)) : null;
                return plain is null ? null : "****" + (plain.Length <= 4 ? plain : plain[^4..]);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return null;
            }
        }

        var bankIds = page.Select(r => r.Line.BankId).OfType<Guid>().Distinct().ToArray();
        var banks = bankIds.Length == 0 ? [] : (await db.Database.SqlQuery<BankName>($"select id as \"Id\", coalesce(name_i18n ->> 'en', code) as \"Name\" from ref.banks where id = any({bankIds})").ToListAsync(ct).ConfigureAwait(false)).ToDictionary(b => b.Id, b => b.Name);
        // The account is a copy of the employee's bank account: its title and masked number follow the caller's field rules on payment lines, line by line (S1.84a, R-2281).
        var lineFields = await fields.PlanAsync(PaymentLineAccess.Fields, PaymentLineAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var payments = page.Select(x => (x.Line, x.BatchNo, x.EmployeeNo, Account: lineFields.OfCovered(x.Line))).Select(x => new ReportPayment(x.Line.ResultId, x.BatchNo ?? string.Empty, x.Line.LineNo, x.Line.PaymentReference, x.EmployeeNo,
            PaymentBatchService.Title(x.Line, x.Account),
            Masked(x.Account.Of("iban") == FieldAccessLevel.Hidden ? null : x.Line.Iban, x.Account.Of("account_number") == FieldAccessLevel.Hidden ? null : x.Line.AccountNumber),
            x.Line.BankId is { } b ? banks.GetValueOrDefault(b) : null, x.Line.PaymentMode ?? string.Empty, x.Line.Status, x.Line.Amount)).ToList();
        return new Built(PayrollReportRules.BankAdvice(payments, totals), totals.Lines, hidden, page.Count(x => x.Line.AccountTitle is not null && lineFields.OfCovered(x.Line).Of("account_title") >= FieldAccessLevel.ReadOnly));
    }

    private static string Name(JsonDocument names) =>
        names.RootElement.ValueKind == JsonValueKind.Object && names.RootElement.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String ? en.GetString() ?? string.Empty : string.Empty;

    private async Task<Dictionary<Guid, string>> UnitNamesAsync(List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var units = await org.FindAsync(OrgRecordKind.OrgUnit, ids, ct).ConfigureAwait(false);
        return units.ToDictionary(u => u.Id, u => u.Name.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) ? en : u.Code);
    }

    private sealed record BankName(Guid Id, string Name);
}

/// <summary>One payroll report as an exportable list (slice S1.40b, FR-HRM-PAY-29, FR-ADM-DAT-04): the export engine asks as the person who requested the file, so the report's permission, the data scope and the salary class apply row by row as on screen. The filter names the run (<c>runId</c>); the cursor is the row offset.</summary>
internal sealed class PayrollReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => PayrollReportCodes.ExportType(reportCode);

    public string ReadPermission => PayslipPermissions.ReportsRead;

    /// <summary>Pay of people (R-2626).</summary>
    public bool HoldsPay => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. (PayrollReportRules.ColumnsOf(reportCode) ?? []).Select(c => (new ExportColumn(c.Key, c.JsonName, c.FieldClass, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var offset = int.TryParse(after, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var o) ? o : 0;
        if (query.Filter.ValueKind != JsonValueKind.Object || !query.Filter.TryGetProperty("runId", out var run) || !Guid.TryParse(run.GetString(), out var runId))
        {
            return new ExportPage(new List<JsonObject>(), null, []);
        }

        var page = await services.GetRequiredService<PayrollReportService>().ReadRowsAsync(reportCode, runId, offset, limit, cancellationToken).ConfigureAwait(false);
        if (page is not { } p)
        {
            return new ExportPage(new List<JsonObject>(), null, []);
        }

        var rows = p.Rows.Select(r => new JsonObject(r.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, JsonSerializer.SerializeToNode(kv.Value, JsonSerializerOptions.Web))))).ToList();
        var shown = (PayrollReportRules.ColumnsOf(reportCode) ?? []).Where(c => c.FieldClass == "salary").Select(c => c.Key).ToList();
        return new ExportPage(rows, p.Next?.ToString(System.Globalization.CultureInfo.InvariantCulture), rows.Count > 0 ? shown : []);
    }
}
