using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>The results the payslip generator is making a PDF for right now: only these are loaded by the template data and only the generator may add a file to them.</summary>
internal sealed class PayslipFiles
{
    private readonly HashSet<Guid> _allowed = [];

    public void Allow(Guid resultId) => _allowed.Add(resultId);

    public void Revoke(Guid resultId) => _allowed.Remove(resultId);

    public bool Allows(Guid resultId) => _allowed.Contains(resultId);
}

/// <summary>
/// Files of a pay result (owner type <c>hrm.pay_results</c>, slice S1.40b): the payslip PDFs. The employee reads their own; read_all holders read within their data scope and salary class; only
/// the generator adds a file (while it is making one). Every file is stored as sensitive, so each download is in the access log (GHR-06).
/// </summary>
internal sealed class PayslipFileOwner(HrmDbContext db, PayslipAccess access, PayslipFiles files) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    /// <summary>
    /// A payslip PDF through the general file routes is a payslip view: the kernel's device gate is asked for the payslip routes' code (review S1.61a M1), so a
    /// phone that is not trusted, or has not proved the password again, is refused it. A browser and the generator pass.
    /// </summary>
    public string DeviceFunction => "hrm.payslip.view";

    public string OwnerType => PayslipEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        var writing = files.Allows(ownerId);
        var read = writing || await access.CanSeeAsync(result, cancellationToken).ConfigureAwait(false);

        return new AttachmentOwnerAccess(result.CompanyId, read, writing, read);
    }
}

/// <summary>
/// The payslip's template data (kernel template mechanism, entity type <c>hrm.pay_results</c>, kind <c>payslip</c>): the person, period, earnings, deductions, employer lines (only when the
/// company's setting shows them), net and year-to-date totals of a locked result. Loaded only for the result the generator is making a document for; the template service logs a rendering that
/// uses salary-class fields and needs <c>doc.templates.generate_salary</c> (ruling Q26). Names, labels and the tax label are template and component data: no statutory text is in the code.
/// </summary>
internal sealed class PayslipTemplateData(HrmDbContext db, IOrgStructure org, ISettings settings, PayslipFiles files, PayslipYtd ytd) : ITemplateDataProvider
{
    public string EntityType => PayslipEvents.OwnerType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.General),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("employee.designation", "text", TemplateFieldClasses.General),
        new("employee.unit", "text", TemplateFieldClasses.General),
        new("employee.joining_date", "date", TemplateFieldClasses.General),
        new("period.run_no", "text", TemplateFieldClasses.General),
        new("period.no", "int", TemplateFieldClasses.General),
        new("period.tax_year", "int", TemplateFieldClasses.General),
        new("period.start_date", "date", TemplateFieldClasses.General),
        new("period.end_date", "date", TemplateFieldClasses.General),
        new("period.payment_date", "date", TemplateFieldClasses.General),
        new("slip.currency", "text", TemplateFieldClasses.General),
        new("slip.version", "int", TemplateFieldClasses.General),
        new("slip.show_employer_cost", "bool", TemplateFieldClasses.General),
        new("slip.paid_days", "qty", TemplateFieldClasses.General),
        new("slip.worked_days", "qty", TemplateFieldClasses.General),
        new("slip.gross", "money", TemplateFieldClasses.Salary),
        new("slip.deductions", "money", TemplateFieldClasses.Salary),
        new("slip.net", "money", TemplateFieldClasses.Salary),
        new("slip.employer_cost", "money", TemplateFieldClasses.Salary),
        new("earnings[].code", "text", TemplateFieldClasses.General),
        new("earnings[].name", "text", TemplateFieldClasses.General),
        new("earnings[].name_ur", "text", TemplateFieldClasses.General),
        new("earnings[].amount", "money", TemplateFieldClasses.Salary),
        new("earnings[].ytd", "money", TemplateFieldClasses.Salary),
        new("deductions[].code", "text", TemplateFieldClasses.General),
        new("deductions[].name", "text", TemplateFieldClasses.General),
        new("deductions[].name_ur", "text", TemplateFieldClasses.General),
        new("deductions[].amount", "money", TemplateFieldClasses.Salary),
        new("deductions[].ytd", "money", TemplateFieldClasses.Salary),
        new("employer[].code", "text", TemplateFieldClasses.General),
        new("employer[].name", "text", TemplateFieldClasses.General),
        new("employer[].name_ur", "text", TemplateFieldClasses.General),
        new("employer[].amount", "money", TemplateFieldClasses.Salary),
        new("employer[].ytd", "money", TemplateFieldClasses.Salary), // the shipped template uses it; missing here, a copy of that template could not be checked or previewed (found in S1.82a)
        new("others[].code", "text", TemplateFieldClasses.General),
        new("others[].name", "text", TemplateFieldClasses.General),
        new("others[].name_ur", "text", TemplateFieldClasses.General),
        new("others[].amount", "money", TemplateFieldClasses.Salary),
        new("ytd.gross", "money", TemplateFieldClasses.Salary),
        new("ytd.deductions", "money", TemplateFieldClasses.Salary),
        new("ytd.net", "money", TemplateFieldClasses.Salary),
        new("ytd.employer_cost", "money", TemplateFieldClasses.Salary),
        new("ytd.taxable_income", "money", TemplateFieldClasses.Salary),
        new("ytd.tax", "money", TemplateFieldClasses.Salary),
        new("ytd.periods", "int", TemplateFieldClasses.General),

        // S1.82a (CR-201, R-2107): the early salary slip, and what a month-end slip took off and carries forward for early payments.
        new("early.provisional", "bool", TemplateFieldClasses.General),
        new("early.release_date", "date", TemplateFieldClasses.General),
        new("early.projected_from", "date", TemplateFieldClasses.General),
        new("early.assumed_days", "int", TemplateFieldClasses.General),
        new("early.show_tax", "bool", TemplateFieldClasses.General),
        new("early.share_percent", "qty", TemplateFieldClasses.Salary),
        new("early.cap_amount", "money", TemplateFieldClasses.Salary),
        new("early.projected_gross", "money", TemplateFieldClasses.Salary),
        new("early.projected_deductions", "money", TemplateFieldClasses.Salary),
        new("early.projected_net", "money", TemplateFieldClasses.Salary),
        new("early.amount", "money", TemplateFieldClasses.Salary),
        new("early.already_paid", "money", TemplateFieldClasses.Salary),
        new("early.carried_forward", "money", TemplateFieldClasses.Salary),
        new("early_lines[].code", "text", TemplateFieldClasses.General),
        new("early_lines[].name", "text", TemplateFieldClasses.General),
        new("early_lines[].name_ur", "text", TemplateFieldClasses.General),
        new("early_lines[].deduction", "bool", TemplateFieldClasses.General),
        new("early_lines[].amount", "money", TemplateFieldClasses.Salary),
        new("early_carried[].period_start", "date", TemplateFieldClasses.General),
        new("early_carried[].balance", "money", TemplateFieldClasses.Salary),
        new("early_carried[].taken", "money", TemplateFieldClasses.Salary),
        new("early_carried[].carried_forward", "money", TemplateFieldClasses.Salary),
    ];

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (!files.Allows(ownerId))
        {
            return null; // a payslip is rendered only by the generator, after its own checks (the locked run, the permission and the scope)
        }

        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstAsync(r => r.Id == result.PayRunId, cancellationToken).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == result.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == result.EmploymentId, cancellationToken).ConfigureAwait(false);
        var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);
        var assignment = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= period.EndDate)
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var companies = await org.FindAsync(OrgRecordKind.Company, [result.CompanyId], cancellationToken).ConfigureAwait(false);
        var units = assignment is null ? [] : await org.FindAsync(OrgRecordKind.OrgUnit, [assignment.OrgUnitId], cancellationToken).ConfigureAwait(false);
        var showEmployer = (await settings.GetAsync(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmPaySlipShowEmployerCost, new SettingContext(result.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value.ValueKind == System.Text.Json.JsonValueKind.True;
        var version = await db.Set<Payslip>().AsNoTracking().Where(p => p.ResultId == result.Id).MaxAsync(p => (int?)p.Version, cancellationToken).ConfigureAwait(false) ?? 0;
        var totals = await ytd.TotalsAsync(result, period, cancellationToken).ConfigureAwait(false);
        var byComponent = await ytd.ByComponentAsync(result, period, cancellationToken).ConfigureAwait(false);

        var lines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where l.ResultId == result.Id
                           orderby c.PayslipOrder, c.Code
                           select new { l.Amount, l.ComponentId, c.Code, c.Kind, c.NameI18n }).ToListAsync(cancellationToken).ConfigureAwait(false);
        List<object?> Section(params string[] kinds) => [.. lines.Where(l => kinds.Contains(l.Kind)).Select(l => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = l.Code, ["name"] = Name(l.NameI18n, "en", l.Code), ["name_ur"] = Name(l.NameI18n, "ur", l.Code), ["amount"] = l.Amount, ["ytd"] = byComponent.GetValueOrDefault(l.ComponentId),
        })];
        DateTime? Date(DateOnly d) => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var trace = await EarlySalary.EarlySalaryReads.TraceAsync(db, result.Id, cancellationToken).ConfigureAwait(false);
        var showTax = await EarlySalary.EarlySalaryReads.ShowsTaxAsync(settings, result.CompanyId, cancellationToken).ConfigureAwait(false);
        var (early, earlyLines) = await EarlyAsync(run, result, trace, showTax, Date, cancellationToken).ConfigureAwait(false);

        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = companies.Count > 0 ? Name(companies[0].Name, "en", string.Empty) : string.Empty },
            ["employee"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["full_name"] = person is null ? string.Empty : string.Join(' ', new[] { person.FirstName, person.MiddleName, person.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))),
                ["employee_no"] = employment.EmployeeNo, ["designation"] = assignment?.Title, ["unit"] = units.Count > 0 ? Name(units[0].Name, "en", string.Empty) : null, ["joining_date"] = Date(employment.JoiningDate),
            },
            ["period"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["run_no"] = run.RunNo, ["no"] = period.PeriodNo, ["tax_year"] = result.TaxYear, ["start_date"] = Date(period.StartDate), ["end_date"] = Date(period.EndDate), ["payment_date"] = Date(trace?.Release?.ReleaseDate ?? period.PaymentDate),
            },
            ["slip"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["currency"] = run.CurrencyCode, ["version"] = version + 1, ["show_employer_cost"] = showEmployer, ["paid_days"] = result.PaidDays, ["worked_days"] = result.WorkedDays,
                ["gross"] = result.Gross, ["deductions"] = result.Deductions, ["net"] = result.Net, ["employer_cost"] = showEmployer ? result.EmployerCost : null,
            },
            ["earnings"] = Section("earning"),
            ["deductions"] = Section("deduction"),
            ["employer"] = showEmployer ? Section("employer_contribution") : new List<object?>(),
            ["others"] = Section("reimbursement", "informational"),
            ["ytd"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["gross"] = totals.Gross, ["deductions"] = totals.Deductions, ["net"] = totals.Net, ["employer_cost"] = showEmployer ? totals.EmployerCost : null,
                ["taxable_income"] = totals.TaxableIncomeYtd, ["tax"] = totals.TaxYtd, ["periods"] = totals.Periods,
            },
            ["early"] = early,
            ["early_lines"] = earlyLines,
            ["early_carried"] = (trace?.Taken ?? []).Select(t => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["period_start"] = Date(t.PeriodStart ?? period.StartDate), ["balance"] = t.Balance, ["taken"] = t.Taken, ["carried_forward"] = t.CarriedForward,
            }).ToList(),
        };
        return new TemplateData(result.CompanyId, values);
    }

    /// <summary>S1.82a: the early salary section, from the result's own trace; only the amount, its date and that it is provisional where the company hides the projected month (R-2107, R-2178).</summary>
    private async Task<(Dictionary<string, object?> Section, List<object?> Lines)> EarlyAsync(PayRun run, PayResult result, EarlySalary.EarlySlip? trace, bool showTax, Func<DateOnly, DateTime?> date, CancellationToken ct)
    {
        var release = trace?.Release;
        var terms = release is null ? null : await db.Set<EarlySalaryRelease>().AsNoTracking()
            .Where(r => r.PayRunId == run.Id && r.EmploymentId == result.EmploymentId && r.Status != EarlySalary.EarlySalaryCodes.Cancelled).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        // R-2107 as ruled in R-2178: where the company hides the projection, nothing it could be worked out from is given: not a line, a total, the share or the cap.
        var shown = showTax ? release : null;
        var section = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["provisional"] = release is not null, ["release_date"] = release is null ? null : date(release.ReleaseDate), ["projected_from"] = shown is null ? null : date(shown.ProjectedFrom),
            ["assumed_days"] = shown?.AssumedDays, ["show_tax"] = shown is not null, ["share_percent"] = shown is null ? null : terms?.SharePercent, ["cap_amount"] = shown is null ? null : terms?.CapAmount,
            ["projected_gross"] = shown?.Gross, ["projected_deductions"] = shown?.Deductions, ["projected_net"] = shown?.Net, ["amount"] = release is null ? null : result.Net,
            ["already_paid"] = trace?.Taken.Sum(t => t.Taken), ["carried_forward"] = trace?.Taken.Sum(t => t.CarriedForward),
        };
        if (shown is null)
        {
            return (section, []);
        }

        var ids = shown.Lines.Select(l => l.ComponentId).ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        return (section, [.. shown.Lines.Where(l => components.ContainsKey(l.ComponentId) && l.Kind is "earning" or "reimbursement" or "deduction")
            .OrderBy(l => l.Kind == "deduction").ThenBy(l => components[l.ComponentId].PayslipOrder).ThenBy(l => components[l.ComponentId].Code, StringComparer.Ordinal)
            .Select(l => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = components[l.ComponentId].Code, ["name"] = Name(components[l.ComponentId].NameI18n, "en", components[l.ComponentId].Code),
                ["name_ur"] = Name(components[l.ComponentId].NameI18n, "ur", components[l.ComponentId].Code), ["deduction"] = l.Kind == "deduction", ["amount"] = l.Amount,
            })]);
    }

    private static string Name(System.Text.Json.JsonDocument names, string language, string fallback) => Name(names.RootElement, language, fallback);

    private static string Name(IReadOnlyDictionary<string, string> names, string language, string fallback) =>
        names.TryGetValue(language, out var own) && !string.IsNullOrWhiteSpace(own) ? own : names.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) ? en : fallback;

    private static string Name(System.Text.Json.JsonElement names, string language, string fallback)
    {
        if (names.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var key in new[] { language, "en" })
            {
                if (names.TryGetProperty(key, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString()!;
                }
            }
        }

        return fallback;
    }
}
