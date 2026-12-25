using System.Text.Json.Nodes;
using Erp.Hrm.Application.Payroll;

namespace Erp.Hrm.Application.Compliance;

/// <summary>Error keys of returns and certificates (slice S1.46b; texts in <c>Compliance/Localization</c>).</summary>
public static class ReturnErrors
{
    public const string TemplateNotReturn = "errors.hrm.return.template_not_return";
    public const string TemplateNotCertificate = "errors.hrm.return.template_not_certificate";
    public const string TemplateInactive = "errors.hrm.return.template_inactive";
    public const string NoDocumentTemplate = "errors.hrm.return.no_document_template";
    public const string RunsRequired = "errors.hrm.return.runs_required";
    public const string RunsTooMany = "errors.hrm.return.runs_too_many";
    public const string RunNotFinal = "errors.hrm.return.run_not_final";
    public const string RunOtherCompany = "errors.hrm.return.run_other_company";

    /// <summary>S1.83b (R-2144): the year to date of the last result is not the income tax the year's results deducted; no certificate is made for the person.</summary>
    public const string CertificateTaxDiffers = "errors.hrm.return.certificate_tax_differs";

    /// <summary>S1.62b (review S1.62 finding 3, R-743): a held-salary release run passes on a salary its held run already reports; a return never takes it.</summary>
    public const string RunPassThrough = "errors.hrm.return.run_pass_through";

    /// <summary>S1.82a (R-2108): an early salary run is provisional; the month's regular run reports its tax and contributions.</summary>
    public const string RunEarlySalary = "errors.hrm.return.run_early_salary";
    public const string PeriodRequired = "errors.hrm.return.period_required";
    public const string TaxYearRequired = "errors.hrm.return.tax_year_required";
    public const string CompanyRequired = "errors.hrm.return.company_required";
    public const string NoResults = "errors.hrm.return.no_results";
    public const string TemplateInvalid = "errors.hrm.return.template_invalid";
    public const string JobParameters = "errors.hrm.return.job_parameters";
    public const string RenderFailed = "errors.hrm.return.render_failed";
    public const string FileUnavailable = "errors.hrm.return.file_unavailable";
}

/// <summary>
/// Pure rules of returns and tax certificates (slice S1.46b; FR-HRM-CPL-02, CPL-05, FR-XM-05). No layout, rate, threshold or deadline is here (AS-4, R-002): a return template names the kernel
/// document template that carries the layout and one of a closed list of data sources; the figures of a certificate are the sums and year-to-date values the payroll engine stored.
/// </summary>
public static class ReturnRules
{
    /// <summary>One row per employee and run, from the run's results (every pay component of the company is available to the layout).</summary>
    public const string RunResults = "run_results";

    /// <summary>One row per employee, scheme and share of a run's contribution lines (S1.37a).</summary>
    public const string ContributionShares = "contribution_shares";

    /// <summary>A certificate: the totals of one employee's results of a tax year.</summary>
    public const string TaxYearTotals = "tax_year_totals";

    public const int MostRuns = 24;
    public const int MostCodeLength = 40;

    public static readonly IReadOnlyList<string> ReturnSources = [RunResults, ContributionShares];

    /// <summary>The runs a return may be made from: locked or later (FR-XM-05: a finalized result never changes).</summary>
    public static readonly IReadOnlyList<string> FinalRunStatuses = ["locked", "paid", "posted", "closed"];

    /// <summary>
    /// Checks a return or certificate template as the pack handler and the service read it (null when it is usable, else a plain sentence). The layout is <c>{"documentTemplate": "&lt;code&gt;"}</c>, the code
    /// of a kernel document template (kind report for a return, kind certificate for a certificate) with English and Urdu blocks; <c>fieldSources</c> is <c>{"source": ...}</c> and, for contribution shares,
    /// optionally <c>{"scheme": "&lt;code&gt;"}</c>. A return is a csv or pdf file, a certificate a pdf.
    /// </summary>
    public static string? CheckTemplate(string kind, string? fileType, JsonObject? layout, JsonObject? fieldSources)
    {
        if (kind is not ("return" or "certificate"))
        {
            return "kind is return or certificate";
        }

        if (fileType is null || (kind == "certificate" ? fileType != "pdf" : fileType is not ("csv" or "pdf")))
        {
            return kind == "certificate" ? "a certificate is a pdf" : "a return is csv or pdf";
        }

        if (layout is null || layout.Count != 1 || layout["documentTemplate"] is not JsonValue code || !code.TryGetValue<string>(out var text) || !CodeShape(text))
        {
            return "layout is {\"documentTemplate\": code} naming a document template (letters, digits, '_', '.' and '-', at most 40)";
        }

        if (fieldSources is null || fieldSources["source"] is not JsonValue source || !source.TryGetValue<string>(out var name))
        {
            return "fieldSources names a source";
        }

        var allowed = kind == "certificate" ? new[] { TaxYearTotals } : [.. ReturnSources];
        if (!allowed.Contains(name, StringComparer.Ordinal))
        {
            return kind == "certificate" ? "a certificate's source is tax_year_totals" : "a return's source is run_results or contribution_shares";
        }

        var extra = fieldSources.Select(p => p.Key).Where(k => k is not ("source" or "scheme")).ToList();
        if (extra.Count > 0)
        {
            return $"unknown fieldSources entries {string.Join(", ", extra)}";
        }

        if (fieldSources["scheme"] is { } scheme && (name != ContributionShares || scheme is not JsonValue s || !s.TryGetValue<string>(out var sc) || !CodeShape(sc)))
        {
            return "scheme is a scheme code and only for contribution_shares";
        }

        return null;
    }

    public static bool CodeShape(string? code) =>
        !string.IsNullOrEmpty(code) && code.Length <= MostCodeLength && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    /// <summary>The version number of the next generation of the same return and period (or certificate and tax year): one more than the highest made (FR-XM-05: earlier versions stay).</summary>
    public static int NextVersion(int? highest) => (highest ?? 0) + 1;

    /// <summary>The label of a return's period when the person named none: the tax year's label of a certificate is its year.</summary>
    public static string CertificatePeriodLabel(int taxYear) => $"TY{taxYear}";

    /// <summary>
    /// A tax year is closed when it has periods and every one of its pay group's periods is closed (Q4); a certificate made before that carries the "provisional" mark.
    /// </summary>
    public static bool IsClosedYear(IReadOnlyCollection<string> periodStatuses)
    {
        ArgumentNullException.ThrowIfNull(periodStatuses);
        return periodStatuses.Count > 0 && periodStatuses.All(s => s == "closed");
    }

    /// <summary>
    /// The figures of a certificate: gross, deductions and net are sums of the employee's final results of the tax year (reversed ones left out). The taxable income and the tax deducted are the year-to-date
    /// values the statutory calculator stored on the latest of them: they hold every payment and every tax, at a separate rate too (<c>TaxCalculation</c>). The separate-rate figures are sums of the results'
    /// own, and the slab figures are the rest (S1.83b, R-2144: before, the separate-rate figures were added a second time). Nothing is worked out again here, so a certificate equals the S1.36 result totals
    /// (FR-HRM-CPL-05).
    /// </summary>
    public static CertificateFigures Figures(IReadOnlyCollection<CertificateResult> results, IReadOnlyCollection<PreviousEmployerLine> previous)
    {
        ArgumentNullException.ThrowIfNull(results);
        ArgumentNullException.ThrowIfNull(previous);
        var ytd = PayslipRules.Ytd([.. results.Select(r => new YtdResult(r.PeriodStart, r.Gross, r.Deductions, r.Net, r.EmployerCost, r.TaxableIncomeYtd, r.TaxYtd, r.LockedAt, r.WorkedOutAt))], DateOnly.MaxValue);
        var separateIncome = results.Sum(r => r.SeparateTaxedIncome);
        var separateTax = results.Sum(r => r.SeparateTax);
        return new CertificateFigures(
            ytd.Gross, ytd.Deductions, ytd.Net, ytd.TaxableIncomeYtd - separateIncome, ytd.TaxYtd - separateTax, separateIncome, separateTax, ytd.TaxableIncomeYtd, ytd.TaxYtd, ytd.Periods,
            previous.Sum(p => p.TaxableIncome), previous.Sum(p => p.TaxDeducted));
    }

    /// <summary>The figures as a JSON object with exact decimal text (money is never a float) and the currency of the pay run they come from.</summary>
    public static JsonObject ToJson(CertificateFigures f, string currency)
    {
        ArgumentNullException.ThrowIfNull(f);
        return new JsonObject
        {
            ["currency"] = currency,
            ["gross"] = Text(f.Gross), ["deductions"] = Text(f.Deductions), ["net"] = Text(f.Net),
            ["slabTaxableIncome"] = Text(f.SlabTaxableIncome), ["slabTax"] = Text(f.SlabTax),
            ["separateTaxedIncome"] = Text(f.SeparateTaxedIncome), ["separateTax"] = Text(f.SeparateTax),
            ["taxableIncome"] = Text(f.TaxableIncome), ["taxDeducted"] = Text(f.TaxDeducted), ["periods"] = f.Periods,
            ["previousEmployerTaxableIncome"] = Text(f.PreviousEmployerTaxableIncome), ["previousEmployerTaxDeducted"] = Text(f.PreviousEmployerTaxDeducted),
        };
    }

    private static string Text(decimal value) => value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One final pay result as a certificate needs it.</summary>
public sealed record CertificateResult(DateOnly PeriodStart, decimal Gross, decimal Deductions, decimal Net, decimal EmployerCost, decimal TaxableIncomeYtd, decimal TaxYtd, decimal SeparateTaxedIncome, decimal SeparateTax, DateTimeOffset? LockedAt, DateTimeOffset WorkedOutAt);

/// <summary>A previous employer's income of the tax year (S1.36b), shown apart from this employer's figures.</summary>
public sealed record PreviousEmployerLine(decimal TaxableIncome, decimal TaxDeducted);

/// <summary>The figures of a certificate; <see cref="TaxableIncome"/> and <see cref="TaxDeducted"/> are the slab figures and the separate-rate ones together.</summary>
public sealed record CertificateFigures(
    decimal Gross, decimal Deductions, decimal Net, decimal SlabTaxableIncome, decimal SlabTax, decimal SeparateTaxedIncome, decimal SeparateTax, decimal TaxableIncome, decimal TaxDeducted, int Periods,
    decimal PreviousEmployerTaxableIncome, decimal PreviousEmployerTaxDeducted);
