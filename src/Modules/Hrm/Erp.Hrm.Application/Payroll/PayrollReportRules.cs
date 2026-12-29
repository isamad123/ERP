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

/// <summary>A report's rows (all of them, or one page of them when the rows were paged in the database) and its totals over every row.</summary>
public sealed record PayrollReportBody(IReadOnlyList<PayrollReportColumn> Columns, IReadOnlyList<Dictionary<string, object?>> Rows, Dictionary<string, object?> Totals);

/// <summary>
/// The totals of every result a report covers (S1.52b, CR-130 b: added up in the database, so a page of rows carries the totals of the whole run). <c>PreviousTaxYtd</c>
/// adds up each result's previous tax to date of the tax year; <c>EmployerContributions</c> the lines of kind employer contribution.
/// </summary>
public sealed record ReportResultTotals(int Employees, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableIncomeYtd, decimal TaxYtd, decimal PreviousTaxYtd,
    decimal EmployerContributions)
{
    public static readonly ReportResultTotals None = new(0, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m);
}

/// <summary>One component's lines over the results a report covers: how many results have it and their amount (S1.52b: added up in the database).</summary>
public sealed record ReportComponentSum(Guid ComponentId, string Code, string Name, string Kind, bool Statutory, string? TaxTreatment, int Employees, decimal Amount);

/// <summary>The counts of the headcount reconciliation over every run employee and result (S1.52b: counted in the database).</summary>
public sealed record ReportHeadcountTotals(int InRun, int WithResult, int Paid, int ZeroOrNegativeNet, IReadOnlyDictionary<string, int> ByStatus)
{
    /// <summary>People employed in the period who are in no run because they are in no pay group (G6, R-3284); null for a run that asks nobody (an off-cycle run).</summary>
    public int? NotInPayGroup { get; init; }
}

/// <summary>The totals of the bank advice over every payment line (S1.52b: added up in the database); <c>ByMode</c> by payment mode (empty text for none).</summary>
public sealed record ReportPaymentTotals(int Lines, decimal Amount, IReadOnlyDictionary<string, decimal> ByMode);

/// <summary>
/// The payroll reports (slice S1.40b Build item 10, FR-HRM-PAY-29, ruling Q6): read views of one run's results, worked out from the results, their lines and the payment lines already stored. Pure: the
/// service hands in the rows the caller may read (data scope and salary class). No tax rate, slab or statutory rule is in here: the tax summary shows the tax figures the run's statutory calculator
/// stored (and the difference to the employee's previous result of the tax year), and the statutory summary groups the lines of the components that the pack flags as statutory. Official return
/// layouts arrive with S1.46.
/// </summary>
public static class PayrollReportRules
{
    private const string Money = "salary";

    /// <summary>The register: one row per result of <paramref name="page"/> (ordered by employee number), the totals of every result.</summary>
    public static PayrollReportBody Register(IReadOnlyList<ReportResult> page, ReportResultTotals totals, Func<Guid?, string?> unitName)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(unitName);
        var rows = page.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["unit"] = unitName(r.UnitId), ["paidDays"] = r.PaidDays, ["gross"] = r.Gross, ["deductions"] = r.Deductions, ["net"] = r.Net, ["employerCost"] = r.EmployerCost,
        }).ToList();
        return new PayrollReportBody(
            [Col("employeeNo"), Col("name"), Col("unit"), Col("paidDays"), Col("gross", Money), Col("deductions", Money), Col("net", Money), Col("employerCost", Money)],
            rows, new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = totals.Employees, ["gross"] = totals.Gross, ["deductions"] = totals.Deductions, ["net"] = totals.Net, ["employerCost"] = totals.EmployerCost });
    }

    /// <summary>The component summary: one row per component (kind, then code), the totals by kind.</summary>
    public static PayrollReportBody ComponentSummary(IReadOnlyList<ReportComponentSum> sums)
    {
        ArgumentNullException.ThrowIfNull(sums);
        var rows = sums.OrderBy(x => KindOrder(x.Kind)).ThenBy(x => x.Code, StringComparer.Ordinal)
            .Select(x => new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = x.Code, ["name"] = x.Name, ["kind"] = x.Kind, ["employees"] = x.Employees, ["amount"] = x.Amount }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kind in sums.Select(l => l.Kind).Distinct().OrderBy(KindOrder))
        {
            totals[kind] = sums.Where(l => l.Kind == kind).Sum(l => l.Amount);
        }

        return new PayrollReportBody([Col("code"), Col("name"), Col("kind"), Col("employees"), Col("amount", Money)], rows, totals);
    }

    /// <summary>The bank advice: one row per payment line of <paramref name="page"/> (batch, then line number), the totals of every line.</summary>
    public static PayrollReportBody BankAdvice(IReadOnlyList<ReportPayment> page, ReportPaymentTotals totals)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(totals);
        var rows = page.OrderBy(p => p.BatchNo, StringComparer.Ordinal).ThenBy(p => p.LineNo).Select(p => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["batchNo"] = p.BatchNo, ["lineNo"] = p.LineNo, ["reference"] = p.Reference, ["employeeNo"] = p.EmployeeNo, ["accountTitle"] = p.AccountTitle, ["account"] = p.AccountMasked, ["bank"] = p.BankName,
            ["mode"] = p.Mode, ["status"] = p.Status, ["amount"] = p.Amount,
        }).ToList();
        var sums = new Dictionary<string, object?>(StringComparer.Ordinal) { ["lines"] = totals.Lines, ["amount"] = totals.Amount };
        foreach (var (mode, amount) in totals.ByMode.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            sums[mode] = amount;
        }

        return new PayrollReportBody([Col("batchNo"), Col("lineNo"), Col("reference"), Col("employeeNo"), Col("accountTitle"), Col("account"), Col("bank"), Col("mode"), Col("status"), Col("amount", Money)], rows, sums);
    }

    /// <summary>
    /// Cost to the company by department: earnings and employer contributions split by each line's cost allocation (the same split the finalized event uses, FR-HRM-PAY-30). A line may
    /// stand for the sum of every line of one component and allocation (the database adds them up for a report, S1.52b): the split of a sum is the sum of the splits.
    /// </summary>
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

    /// <summary>The employer cost: one row per result of <paramref name="page"/> with its employer contributions (<paramref name="employerByResult"/>), the totals of every result.</summary>
    public static PayrollReportBody EmployerCost(IReadOnlyList<ReportResult> page, ReportResultTotals totals, IReadOnlyDictionary<Guid, decimal> employerByResult)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(totals);
        ArgumentNullException.ThrowIfNull(employerByResult);
        var rows = page.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["gross"] = r.Gross, ["employerContributions"] = employerByResult.GetValueOrDefault(r.ResultId), ["employerCost"] = r.EmployerCost,
        }).ToList();
        return new PayrollReportBody([Col("employeeNo"), Col("name"), Col("gross", Money), Col("employerContributions", Money), Col("employerCost", Money)], rows,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = totals.Employees, ["gross"] = totals.Gross, ["employerContributions"] = totals.EmployerContributions, ["employerCost"] = totals.EmployerCost });
    }

    /// <summary>Who is in the run and who has a result: one row per employee of <paramref name="page"/> (first who is in no pay group and so in no run, then the ones without a calculated status, then by employee number), every status counted.</summary>
    public static PayrollReportBody Headcount(IReadOnlyList<ReportRunEmployee> page, ReportHeadcountTotals totals)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(totals);
        var rows = page.OrderBy(p => p.Status == PayFlags.NotInPayGroup ? 0 : p.Status == "calculated" ? 2 : 1).ThenBy(p => p.EmployeeNo, StringComparer.Ordinal).Select(p => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = p.EmployeeNo, ["status"] = p.Status, ["hasResult"] = p.HasResult, ["flags"] = string.Join(", ", p.Flags),
        }).ToList();
        var sums = new Dictionary<string, object?>(StringComparer.Ordinal) { ["inRun"] = totals.InRun, ["withResult"] = totals.WithResult, ["withoutResult"] = totals.InRun - totals.WithResult, ["paid"] = totals.Paid, ["zeroOrNegativeNet"] = totals.ZeroOrNegativeNet };
        if (totals.NotInPayGroup is { } outside)
        {
            sums["notInPayGroup"] = outside;
        }

        foreach (var (status, count) in totals.ByStatus.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            sums["status_" + status] = count;
        }

        return new PayrollReportBody([Col("employeeNo"), Col("status"), Col("hasResult"), Col("flags")], rows, sums);
    }

    /// <summary>The tax figures the run's statutory calculator stored, and this period's tax as the difference to the employee's previous result of the tax year; no tax is worked out here.</summary>
    public static PayrollReportBody TaxSummary(IReadOnlyList<ReportResult> page, ReportResultTotals totals)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(totals);
        var rows = page.OrderBy(r => r.EmployeeNo, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employeeNo"] = r.EmployeeNo, ["name"] = r.Name, ["taxYear"] = r.TaxYear, ["taxableIncomeYtd"] = r.TaxableIncomeYtd, ["taxYtd"] = r.TaxYtd, ["taxThisPeriod"] = r.TaxYtd - r.PreviousTaxYtd,
        }).ToList();
        return new PayrollReportBody([Col("employeeNo"), Col("name"), Col("taxYear"), Col("taxableIncomeYtd", Money), Col("taxYtd", Money), Col("taxThisPeriod", Money)], rows,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["employees"] = totals.Employees, ["taxableIncomeYtd"] = totals.TaxableIncomeYtd, ["taxYtd"] = totals.TaxYtd, ["taxThisPeriod"] = totals.TaxYtd - totals.PreviousTaxYtd });
    }

    /// <summary>The components the pack flags as statutory, by component (generic: official return layouts are S1.46).</summary>
    public static PayrollReportBody StatutorySummary(IReadOnlyList<ReportComponentSum> sums)
    {
        ArgumentNullException.ThrowIfNull(sums);
        var statutory = sums.Where(l => l.Statutory).ToList();
        var rows = statutory.OrderBy(x => KindOrder(x.Kind)).ThenBy(x => x.Code, StringComparer.Ordinal)
            .Select(x => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = x.Code, ["name"] = x.Name, ["kind"] = x.Kind, ["taxTreatment"] = x.TaxTreatment, ["employees"] = x.Employees, ["amount"] = x.Amount,
            }).ToList();
        var totals = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kind in statutory.Select(x => x.Kind).Distinct().OrderBy(KindOrder))
        {
            totals[kind] = statutory.Where(l => l.Kind == kind).Sum(l => l.Amount);
        }

        return new PayrollReportBody([Col("code"), Col("name"), Col("kind"), Col("taxTreatment"), Col("employees"), Col("amount", Money)], rows, totals);
    }

    /// <summary>The totals of a set of results and their lines worked out in memory (the database adds them up for a report; tests and small sets use this).</summary>
    public static ReportResultTotals TotalsOf(IReadOnlyList<ReportResult> results, IReadOnlyList<ReportLine>? lines = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        var ids = results.Select(r => r.ResultId).ToHashSet();
        return new ReportResultTotals(results.Count, results.Sum(r => r.Gross), results.Sum(r => r.Deductions), results.Sum(r => r.Net), results.Sum(r => r.EmployerCost),
            results.Sum(r => r.TaxableIncomeYtd), results.Sum(r => r.TaxYtd), results.Sum(r => r.PreviousTaxYtd),
            (lines ?? []).Where(l => l.Kind == "employer_contribution" && ids.Contains(l.ResultId)).Sum(l => l.Amount));
    }

    /// <summary>The lines added up by component, worked out in memory (the database does it for a report): the results that have the component and their amount.</summary>
    public static IReadOnlyList<ReportComponentSum> SumsOf(IReadOnlyList<ReportLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return [.. lines.GroupBy(l => l.ComponentId).Select(g => new ReportComponentSum(g.Key, g.First().Code, g.First().Name, g.First().Kind, g.First().Statutory, g.First().TaxTreatment,
            g.Select(l => l.ResultId).Distinct().Count(), g.Sum(l => l.Amount)))];
    }

    /// <summary>The counts of the headcount reconciliation worked out in memory (the database counts them for a report).</summary>
    public static ReportHeadcountTotals HeadcountOf(IReadOnlyList<ReportRunEmployee> people, IReadOnlyList<ReportResult> results)
    {
        ArgumentNullException.ThrowIfNull(people);
        ArgumentNullException.ThrowIfNull(results);
        return new ReportHeadcountTotals(people.Count, people.Count(p => p.HasResult), results.Count(r => r.Net > 0m), results.Count(r => r.Net <= 0m),
            people.GroupBy(p => p.Status).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));
    }

    /// <summary>Each result's employer contributions (the lines of kind employer contribution), worked out in memory (the database adds them up for a report's page).</summary>
    public static IReadOnlyDictionary<Guid, decimal> EmployerOf(IReadOnlyList<ReportLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        return lines.Where(l => l.Kind == "employer_contribution").GroupBy(l => l.ResultId).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
    }

    /// <summary>The totals of the bank advice worked out in memory (the database adds them up for a report).</summary>
    public static ReportPaymentTotals PaymentsOf(IReadOnlyList<ReportPayment> payments)
    {
        ArgumentNullException.ThrowIfNull(payments);
        return new ReportPaymentTotals(payments.Count, payments.Sum(p => p.Amount), payments.GroupBy(p => p.Mode).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount), StringComparer.Ordinal));
    }

    private static PayrollReportColumn Col(string name, string? fieldClass = null) => new(name, name, fieldClass);

    private static int KindOrder(string kind) => kind switch { "earning" => 0, "reimbursement" => 1, "deduction" => 2, "employer_contribution" => 3, _ => 4 };

    /// <summary>The column names of a report (the export engine asks without a run).</summary>
    public static IReadOnlyList<PayrollReportColumn>? ColumnsOf(string code) => code switch
    {
        PayrollReportCodes.Register => Register([], ReportResultTotals.None, _ => null).Columns,
        PayrollReportCodes.ComponentSummary => ComponentSummary([]).Columns,
        PayrollReportCodes.BankAdvice => BankAdvice([], PaymentsOf([])).Columns,
        PayrollReportCodes.DepartmentCosting => Costing([], false, _ => null).Columns,
        PayrollReportCodes.CostCentreCosting => Costing([], true, _ => null).Columns,
        PayrollReportCodes.EmployerCost => EmployerCost([], ReportResultTotals.None, new Dictionary<Guid, decimal>()).Columns,
        PayrollReportCodes.HeadcountReconciliation => Headcount([], HeadcountOf([], [])).Columns,
        PayrollReportCodes.TaxSummary => TaxSummary([], ReportResultTotals.None).Columns,
        PayrollReportCodes.StatutorySummary => StatutorySummary([]).Columns,
        _ => null,
    };
}
