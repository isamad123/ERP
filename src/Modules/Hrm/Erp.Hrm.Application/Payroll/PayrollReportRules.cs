using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>One column of a payroll report: its key, its name in the JSON answer and the field class of its values (<c>salary</c> for amounts, GHR-06).</summary>
public sealed record PayrollReportColumn(string Key, string JsonName, string? FieldClass);

/// <summary>A pay result as the reports read it (only results the caller may read with the salary class reach a report).</summary>
public sealed record ReportResult(Guid ResultId, Guid EmploymentId, string EmployeeNo, string Name, Guid? UnitId, int TaxYear, decimal PaidDays, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost,
    decimal TaxableIncomeYtd, decimal TaxYtd, decimal PreviousTaxYtd);

/// <summary>A result line with what a report needs of its component.</summary>
public sealed record ReportLine(Guid ResultId, Guid ComponentId, string Code, string Name, string Kind, bool Statutory, string? TaxTreatment, decimal Amount, string Allocation);

/// <summary>One payment line of the run (accounts masked already).</summary>
public sealed record ReportPayment(Guid ResultId, string BatchNo, int? LineNo, string? Reference, string EmployeeNo, string? AccountTitle, string? AccountMasked, string? BankName, string Mode, string Status, decimal Amount);

/// <summary>A run employee's state for the headcount reconciliation.</summary>
public sealed record ReportRunEmployee(Guid EmploymentId, string EmployeeNo, string Status, bool HasResult, IReadOnlyList<string> Flags);

/// <summary>A report's rows and totals before paging.</summary>
public sealed record PayrollReportBody(IReadOnlyList<PayrollReportColumn> Columns, IReadOnlyList<Dictionary<string, object?>> Rows, Dictionary<string, object?> Totals);

/// <summary>
/// The payroll reports (slice S1.40b Build item 10, FR-HRM-PAY-29, ruling Q6): read views of one run's results, worked out from the results, their lines and the payment lines already stored. Pure: the
/// service hands in the rows the caller may read (data scope and salary class). No tax rate, slab or statutory rule is in here: the tax summary shows the tax figures the run's statutory calculator
/// stored (and the difference to the employee's previous result of the tax year), and the statutory summary groups the lines of the components that the pack flags as statutory. Official return
/// layouts arrive with S1.46.
/// </summary>
public static class PayrollReportRules
{
    private const string Money = "salary";

    public static PayrollReportBody Register(IReadOnlyList<ReportResult> results, Func<Guid?, string?> unitName)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(unitName);
        var rows = results.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["unit"] = unitName(r.UnitId), ["paidDays"] = r.PaidDays, ["gross"] = r.Gross, ["deductions"] = r.Deductions, ["net"] = r.Net, ["employerCost"] = r.EmployerCost,
        }).ToList();
        return new PayrollReportBody(
            [Col("employeeNo"), Col("name"), Col("unit"), Col("paidDays"), Col("gross", Money), Col("deductions", Money), Col("net", Money), Col("employerCost", Money)],
            rows, new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = results.Count, ["gross"] = results.Sum(r => r.Gross), ["deductions"] = results.Sum(r => r.Deductions), ["net"] = results.Sum(r => r.Net), ["employerCost"] = results.Sum(r => r.EmployerCost) });
    }

    public static PayrollReportBody ComponentSummary(IReadOnlyList<ReportLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var rows = lines.GroupBy(l => l.ComponentId).Select(g => new { First = g.First(), Count = g.Select(l => l.ResultId).Distinct().Count(), Total = g.Sum(l => l.Amount) })
            .OrderBy(x => KindOrder(x.First.Kind)).ThenBy(x => x.First.Code, StringComparer.Ordinal)
            .Select(x => new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = x.First.Code, ["name"] = x.First.Name, ["kind"] = x.First.Kind, ["employees"] = x.Count, ["amount"] = x.Total }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kind in lines.Select(l => l.Kind).Distinct().OrderBy(KindOrder))
        {
            totals[kind] = lines.Where(l => l.Kind == kind).Sum(l => l.Amount);
        }

        return new PayrollReportBody([Col("code"), Col("name"), Col("kind"), Col("employees"), Col("amount", Money)], rows, totals);
    }

    public static PayrollReportBody BankAdvice(IReadOnlyList<ReportPayment> payments)
    {
        ArgumentNullException.ThrowIfNull(payments);
        var rows = payments.OrderBy(p => p.BatchNo, StringComparer.Ordinal).ThenBy(p => p.LineNo).Select(p => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["batchNo"] = p.BatchNo, ["lineNo"] = p.LineNo, ["reference"] = p.Reference, ["employeeNo"] = p.EmployeeNo, ["accountTitle"] = p.AccountTitle, ["account"] = p.AccountMasked, ["bank"] = p.BankName,
            ["mode"] = p.Mode, ["status"] = p.Status, ["amount"] = p.Amount,
        }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal) { ["lines"] = payments.Count, ["amount"] = payments.Sum(p => p.Amount) };
        foreach (var mode in payments.Select(p => p.Mode).Distinct().OrderBy(m => m, StringComparer.Ordinal))
        {
            totals[mode] = payments.Where(p => p.Mode == mode).Sum(p => p.Amount);
        }

        return new PayrollReportBody([Col("batchNo"), Col("lineNo"), Col("reference"), Col("employeeNo"), Col("accountTitle"), Col("account"), Col("bank"), Col("mode"), Col("status"), Col("amount", Money)], rows, totals);
    }

    /// <summary>Cost to the company by department: earnings and employer contributions split by each line's cost allocation (the same split the finalized event uses, FR-HRM-PAY-30).</summary>
    public static PayrollReportBody Costing(IReadOnlyList<ReportLine> lines, bool byCostCentre, Func<Guid?, string?> unitName)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(unitName);
        var costed = lines.Where(l => l.Kind is "earning" or "employer_contribution" or "reimbursement").ToList();
        var totals = PayAllocationRules.Totals(costed.GroupBy(l => (l.ComponentId, l.Allocation)).Select(g => new PayAllocatedSum(g.Key.ComponentId, g.Key.Allocation, g.Sum(l => l.Amount))));
        var kind = costed.GroupBy(l => l.ComponentId).ToDictionary(g => g.Key, g => g.First().Kind);
        var groups = totals.GroupBy(t => byCostCentre ? (t.CostCenterRef ?? string.Empty, t.Project ?? string.Empty, (Guid?)null) : (string.Empty, string.Empty, t.DepartmentId))
            .Select(g => new
            {
                g.Key,
                Earnings = g.Where(t => kind[t.ComponentId] != "employer_contribution").Sum(t => t.Amount),
                Employer = g.Where(t => kind[t.ComponentId] == "employer_contribution").Sum(t => t.Amount),
            })
            .OrderBy(x => byCostCentre ? x.Key.Item1 : unitName(x.Key.Item3) ?? string.Empty, StringComparer.Ordinal).ThenBy(x => x.Key.Item2, StringComparer.Ordinal).ToList();
        var rows = groups.Select(x =>
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (byCostCentre)
            {
                row["costCentre"] = x.Key.Item1.Length == 0 ? null : x.Key.Item1;
                row["project"] = x.Key.Item2.Length == 0 ? null : x.Key.Item2;
            }
            else
            {
                row["department"] = unitName(x.Key.Item3);
            }

            row["earnings"] = x.Earnings;
            row["employerContributions"] = x.Employer;
            row["total"] = x.Earnings + x.Employer;
            return row;
        }).ToList();
        var head = byCostCentre ? new[] { Col("costCentre"), Col("project") } : [Col("department")];
        return new PayrollReportBody([.. head, Col("earnings", Money), Col("employerContributions", Money), Col("total", Money)], rows,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["earnings"] = groups.Sum(x => x.Earnings), ["employerContributions"] = groups.Sum(x => x.Employer), ["total"] = groups.Sum(x => x.Earnings + x.Employer) });
    }

    public static PayrollReportBody EmployerCost(IReadOnlyList<ReportResult> results, IReadOnlyList<ReportLine> lines)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(lines);
        var employer = lines.Where(l => l.Kind == "employer_contribution").GroupBy(l => l.ResultId).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        var rows = results.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["gross"] = r.Gross, ["employerContributions"] = employer.GetValueOrDefault(r.ResultId), ["employerCost"] = r.EmployerCost,
        }).ToList();
        return new PayrollReportBody([Col("employeeNo"), Col("name"), Col("gross", Money), Col("employerContributions", Money), Col("employerCost", Money)], rows,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = results.Count, ["gross"] = results.Sum(r => r.Gross), ["employerContributions"] = results.Sum(r => employer.GetValueOrDefault(r.ResultId)), ["employerCost"] = results.Sum(r => r.EmployerCost) });
    }

    /// <summary>Who is in the run and who has a result: every status of a run employee counted, the people without a result listed with their state and flags.</summary>
    public static PayrollReportBody Headcount(IReadOnlyList<ReportRunEmployee> people, IReadOnlyList<ReportResult> results)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(results);
        var rows = people.OrderBy(p => p.Status == "calculated" ? 1 : 0).ThenBy(p => p.EmployeeNo, StringComparer.Ordinal).Select(p => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = p.EmployeeNo, ["status"] = p.Status, ["hasResult"] = p.HasResult, ["flags"] = string.Join(", ", p.Flags),
        }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal) { ["inRun"] = people.Count, ["withResult"] = people.Count(p => p.HasResult), ["withoutResult"] = people.Count(p => !p.HasResult), ["paid"] = results.Count(r => r.Net > 0m), ["zeroOrNegativeNet"] = results.Count(r => r.Net <= 0m) };
        foreach (var status in people.Select(p => p.Status).Distinct().OrderBy(s => s, StringComparer.Ordinal))
        {
            totals["status_" + status] = people.Count(p => p.Status == status);
        }

        return new PayrollReportBody([Col("employeeNo"), Col("status"), Col("hasResult"), Col("flags")], rows, totals);
    }

    /// <summary>The tax figures the run's statutory calculator stored, and this period's tax as the difference to the employee's previous result of the tax year; no tax is worked out here.</summary>
    public static PayrollReportBody TaxSummary(IReadOnlyList<ReportResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var rows = results.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["taxYear"] = r.TaxYear, ["taxableIncomeYtd"] = r.TaxableIncomeYtd, ["taxYtd"] = r.TaxYtd, ["taxThisPeriod"] = r.TaxYtd - r.PreviousTaxYtd,
        }).ToList();
        return new PayrollReportBody([Col("employeeNo"), Col("name"), Col("taxYear"), Col("taxableIncomeYtd", Money), Col("taxYtd", Money), Col("taxThisPeriod", Money)], rows,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = results.Count, ["taxableIncomeYtd"] = results.Sum(r => r.TaxableIncomeYtd), ["taxYtd"] = results.Sum(r => r.TaxYtd), ["taxThisPeriod"] = results.Sum(r => r.TaxYtd - r.PreviousTaxYtd) });
    }

    /// <summary>The lines of the components the pack flags as statutory, by component (generic: official return layouts are S1.46).</summary>
    public static PayrollReportBody StatutorySummary(IReadOnlyList<ReportLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var rows = lines.Where(l => l.Statutory).GroupBy(l => l.ComponentId).Select(g => new { First = g.First(), Count = g.Select(l => l.ResultId).Distinct().Count(), Total = g.Sum(l => l.Amount) })
            .OrderBy(x => KindOrder(x.First.Kind)).ThenBy(x => x.First.Code, StringComparer.Ordinal)
            .Select(x => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = x.First.Code, ["name"] = x.First.Name, ["kind"] = x.First.Kind, ["taxTreatment"] = x.First.TaxTreatment, ["employees"] = x.Count, ["amount"] = x.Total,
            }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kind in rows.Select(r => (string)r["kind"]!).Distinct().OrderBy(KindOrder))
        {
            totals[kind] = lines.Where(l => l.Statutory && l.Kind == kind).Sum(l => l.Amount);
        }

        return new PayrollReportBody([Col("code"), Col("name"), Col("kind"), Col("taxTreatment"), Col("employees"), Col("amount", Money)], rows, totals);
    }

    private static PayrollReportColumn Col(string name, string? fieldClass = null) => new(name, name, fieldClass);

    private static int KindOrder(string kind) => kind switch { "earning" => 0, "reimbursement" => 1, "deduction" => 2, "employer_contribution" => 3, _ => 4 };

    /// <summary>The column names of a report (the export engine asks without a run).</summary>
    public static IReadOnlyList<PayrollReportColumn>? ColumnsOf(string code) => code switch
    {
        PayrollReportCodes.Register => Register([], _ => null).Columns,
        PayrollReportCodes.ComponentSummary => ComponentSummary([]).Columns,
        PayrollReportCodes.BankAdvice => BankAdvice([]).Columns,
        PayrollReportCodes.DepartmentCosting => Costing([], false, _ => null).Columns,
        PayrollReportCodes.CostCentreCosting => Costing([], true, _ => null).Columns,
        PayrollReportCodes.EmployerCost => EmployerCost([], []).Columns,
        PayrollReportCodes.HeadcountReconciliation => Headcount([], []).Columns,
        PayrollReportCodes.TaxSummary => TaxSummary([]).Columns,
        PayrollReportCodes.StatutorySummary => StatutorySummary([]).Columns,
        _ => null,
    };
}
