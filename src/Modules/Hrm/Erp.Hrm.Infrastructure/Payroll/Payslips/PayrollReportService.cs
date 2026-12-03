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
        if (run is null || !await scope.AllowsAsync(run, PayRunAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var (body, hidden) = await BuildAsync(code, run, cancellationToken).ConfigureAwait(false);
        var page = body.Rows.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 1000)).ToList();
        if (page.Count > 0 && body.Columns.Any(c => c.FieldClass == "salary"))
        {
            await accessLog.RecordAsync("hrm.pay_results", run.Id, [.. body.Columns.Where(c => c.FieldClass == "salary").Select(c => c.Key)], "view", page.Count, cancellationToken).ConfigureAwait(false); // before the answer leaves (GHR-06)
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            code, runId = run.Id, runNo = run.RunNo, runStatus = run.Status, currencyCode = run.CurrencyCode, columns = body.Columns.Select(c => new { c.JsonName, c.FieldClass }),
            rows = page, total = body.Rows.Count, totals = body.Totals, hiddenRows = hidden,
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
        if (run is null || !await scope.AllowsAsync(run, PayRunAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return null;
        }

        var (body, _) = await BuildAsync(code, run, ct).ConfigureAwait(false);
        var page = body.Rows.Skip(offset).Take(limit).ToList();
        if (page.Count > 0 && body.Columns.Any(c => c.FieldClass == "salary"))
        {
            await accessLog.RecordAsync("hrm.pay_results", run.Id, [.. body.Columns.Where(c => c.FieldClass == "salary").Select(c => c.Key)], "export", page.Count, ct).ConfigureAwait(false);
        }

        return (page, offset + page.Count < body.Rows.Count ? offset + page.Count : null);
    }

    private async Task<(PayrollReportBody Body, int Hidden)> BuildAsync(string code, PayRun run, CancellationToken ct)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);
        var scoped = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = scoped.Count == 0 ? [] : await plan.ResolveAsync(scoped, Source, ct).ConfigureAwait(false);
        var visible = scoped.Where((_, i) => access[i].Of("net") >= FieldAccessLevel.ReadOnly).ToList();
        var hidden = scoped.Count - visible.Count;

        if (code == PayrollReportCodes.HeadcountReconciliation)
        {
            var scopedPeople = await (await scope.ApplyAsync(db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id), PayRunEmployeeAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ToListAsync(ct).ConfigureAwait(false);
            var ids = scopedPeople.Select(p => p.EmploymentId).ToList();
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
            var has = scoped.Select(r => r.EmploymentId).ToHashSet();
            var people = scopedPeople.Select(p => new ReportRunEmployee(p.EmploymentId, numbers.GetValueOrDefault(p.EmploymentId, string.Empty), p.Status, has.Contains(p.EmploymentId), p.ValidationFlags)).ToList();
            return (PayrollReportRules.Headcount(people, await ReportResultsAsync(visible, period, run, ct).ConfigureAwait(false)), hidden);
        }

        var results = await ReportResultsAsync(visible, period, run, ct).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(results.Select(r => r.UnitId).OfType<Guid>().Distinct().ToList(), ct).ConfigureAwait(false);
        string? UnitName(Guid? id) => id is { } u ? unitNames.GetValueOrDefault(u) : null;
        var body = code switch
        {
            PayrollReportCodes.Register => PayrollReportRules.Register(results, UnitName),
            PayrollReportCodes.EmployerCost => PayrollReportRules.EmployerCost(results, await LinesAsync(visible, period, ct).ConfigureAwait(false)),
            PayrollReportCodes.TaxSummary => PayrollReportRules.TaxSummary(results),
            PayrollReportCodes.BankAdvice => PayrollReportRules.BankAdvice(await PaymentsAsync(run, visible, ct).ConfigureAwait(false)),
            PayrollReportCodes.ComponentSummary => PayrollReportRules.ComponentSummary(await LinesAsync(visible, period, ct).ConfigureAwait(false)),
            PayrollReportCodes.StatutorySummary => PayrollReportRules.StatutorySummary(await LinesAsync(visible, period, ct).ConfigureAwait(false)),
            PayrollReportCodes.DepartmentCosting => await CostingAsync(visible, period, false, ct).ConfigureAwait(false),
            _ => await CostingAsync(visible, period, true, ct).ConfigureAwait(false),
        };
        return (body, hidden);
    }

    private async Task<PayrollReportBody> CostingAsync(List<PayResult> visible, PayPeriod period, bool byCostCentre, CancellationToken ct)
    {
        var lines = await LinesAsync(visible, period, ct).ConfigureAwait(false);
        var ids = lines.SelectMany(l => PayAllocationRules.SharesOf(l.Allocation)).Select(s => s.DepartmentId).OfType<Guid>().Distinct().ToList();
        var names = await UnitNamesAsync(ids, ct).ConfigureAwait(false);
        return PayrollReportRules.Costing(lines, byCostCentre, id => id is { } u ? names.GetValueOrDefault(u) : null);
    }

    private async Task<IReadOnlyList<ReportResult>> ReportResultsAsync(List<PayResult> visible, PayPeriod period, PayRun run, CancellationToken ct)
    {
        var employmentIds = visible.Select(r => r.EmploymentId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where employmentIds.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, p.FirstName, p.MiddleName, p.LastName }).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var assignments = (await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => employmentIds.Contains(a.EmploymentId) && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo >= period.EndDate)).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.ValidFrom).First().OrgUnitId);
        var years = visible.Select(r => r.TaxYear).Distinct().ToList();
        var previous = (await (from r in db.Set<PayResult>().AsNoTracking()
                               join run2 in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run2.Id
                               join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                               where employmentIds.Contains(r.EmploymentId) && years.Contains(r.TaxYear) && p.StartDate < period.StartDate && Final.Contains(run2.Status)
                               select new { r.EmploymentId, r.TaxYear, p.StartDate, r.TaxYtd }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(x => (x.EmploymentId, x.TaxYear)).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.StartDate).First().TaxYtd);
        return [.. visible.Select(r =>
        {
            var p = people.GetValueOrDefault(r.EmploymentId);
            var name = p is null ? string.Empty : string.Join(' ', new[] { p.FirstName, p.MiddleName, p.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new ReportResult(r.Id, r.EmploymentId, p?.EmployeeNo ?? string.Empty, name, assignments.TryGetValue(r.EmploymentId, out var unit) ? unit : null, r.TaxYear, r.PaidDays, r.Gross, r.Deductions, r.Net,
                r.EmployerCost, r.TaxableIncomeYtd, r.TaxYtd, previous.GetValueOrDefault((r.EmploymentId, r.TaxYear)));
        })];
    }

    private async Task<IReadOnlyList<ReportLine>> LinesAsync(List<PayResult> visible, PayPeriod period, CancellationToken ct)
    {
        // The run's lines are reached through its results (index on the run, then on each result), then kept for the visible results: a list of
        // every result's key made PostgreSQL read every line of every run of the history (S1.52 load test, R-525: 2 to 3 seconds at 10,000 employees).
        var visibleIds = visible.Select(r => r.Id).ToHashSet();
        var runIds = visible.Select(r => r.PayRunId).Distinct().ToList();
        var rows = (await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where runIds.Contains(r.PayRunId)
                           select new { l.ResultId, l.ComponentId, l.Amount, l.CostAllocation, c.Code, c.Kind, c.NameI18n }).ToListAsync(ct).ConfigureAwait(false))
            .Where(x => visibleIds.Contains(x.ResultId)).ToList();
        var componentIds = rows.Select(r => r.ComponentId).Distinct().ToList();
        var versions = (await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= period.EndDate).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(v => v.ComponentId).ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.ValidFrom).First());
        return [.. rows.Select(r =>
        {
            var v = versions.GetValueOrDefault(r.ComponentId);
            var statutory = v is not null && v.StatutoryFlags.RootElement.ValueKind == JsonValueKind.Object && v.StatutoryFlags.RootElement.TryGetProperty("statutory", out var s) && s.ValueKind == JsonValueKind.True;
            return new ReportLine(r.ResultId, r.ComponentId, r.Code, Name(r.NameI18n), r.Kind, statutory, v?.TaxTreatment, r.Amount, r.CostAllocation.RootElement.GetRawText());
        })];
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

    private async Task<IReadOnlyList<ReportPayment>> PaymentsAsync(PayRun run, List<PayResult> visible, CancellationToken ct)
    {
        var resultIds = visible.Select(r => r.Id).ToList();
        var rows = await (from l in db.Set<PaymentLine>().AsNoTracking()
                          join b in db.Set<PaymentBatch>().AsNoTracking() on l.BatchId equals b.Id
                          join r in db.Set<PayResult>().AsNoTracking() on l.ResultId equals r.Id
                          join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                          where resultIds.Contains(l.ResultId) && b.PayRunId == run.Id && b.Status != "cancelled"
                          select new { Line = l, b.BatchNo, e.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false);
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

        var bankIds = rows.Select(r => r.Line.BankId).OfType<Guid>().Distinct().ToArray();
        var banks = bankIds.Length == 0 ? [] : (await db.Database.SqlQuery<BankName>($"select id as \"Id\", coalesce(name_i18n ->> 'en', code) as \"Name\" from ref.banks where id = any({bankIds})").ToListAsync(ct).ConfigureAwait(false)).ToDictionary(b => b.Id, b => b.Name);
        return [.. rows.Select(x => new ReportPayment(x.Line.ResultId, x.BatchNo ?? string.Empty, x.Line.LineNo, x.Line.PaymentReference, x.EmployeeNo, x.Line.AccountTitle, Masked(x.Line.Iban, x.Line.AccountNumber),
            x.Line.BankId is { } b ? banks.GetValueOrDefault(b) : null, x.Line.PaymentMode ?? string.Empty, x.Line.Status, x.Line.Amount))];
    }

    private sealed record BankName(Guid Id, string Name);
}

/// <summary>One payroll report as an exportable list (slice S1.40b, FR-HRM-PAY-29, FR-ADM-DAT-04): the export engine asks as the person who requested the file, so the report's permission, the data scope and the salary class apply row by row as on screen. The filter names the run (<c>runId</c>); the cursor is the row offset.</summary>
internal sealed class PayrollReportExportReader(IServiceProvider services, string reportCode) : IExportRowReader
{
    public string Code => PayrollReportCodes.ExportType(reportCode);

    public string ReadPermission => PayslipPermissions.ReportsRead;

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
