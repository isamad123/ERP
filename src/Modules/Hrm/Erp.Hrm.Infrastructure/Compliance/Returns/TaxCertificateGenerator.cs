using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>A certificate the generator made, not yet written to the table.</summary>
internal sealed record MadeCertificate(Guid Id, Guid CompanyId, Guid EmploymentId, int TaxYear, int Version, bool Provisional, string TemplateCode, int TemplateVersion, Guid DocumentId, Guid? FileId, JsonObject Figures, Guid[] RunIds, string? Reason);

/// <summary>The certificate template of a company: the statutory template row and the kernel document template it names.</summary>
internal sealed record CertificateTemplate(StatutoryReturnTemplate Row, TemplateView Document);

/// <summary>
/// Makes annual tax statements and certificates (slice S1.46b Build item 6; FR-HRM-CPL-05, FR-XM-05). One PDF per employee and tax year from the company's certificate template (pack or customer data; the
/// kernel document template carries the English and Urdu blocks and the layout), as the person who asked and only for employees whose results that person may read with the salary class. The figures are
/// the sums and year-to-date values the payroll engine stored on the employee's final, non-reversed results of that tax year (<see cref="ReturnRules.Figures"/>): nothing is worked out again, so the
/// certificate equals the S1.36 totals. A year not yet closed gives a "provisional" certificate (Q4). A regeneration is a new version; earlier versions stay (FR-XM-05).
/// </summary>
internal sealed class TaxCertificateGenerator(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, IOrgStructure org, ITemplateDocuments templates, ReturnFiles files)
{
    private DbContextScopeSource Source => new(db);

    /// <summary>The active certificate template (the named one, else the company's only one by code order) and the active document template it names; null with an error key when there is none.</summary>
    public async Task<(CertificateTemplate? Template, string? Error)> TemplateAsync(Guid companyId, Guid? templateId, CancellationToken ct)
    {
        var q = db.Set<StatutoryReturnTemplate>().AsNoTracking().Where(t => t.CompanyId == companyId && t.Kind == ReturnEvents.Certificate && t.IsActive);
        var row = templateId is { } id ? await q.FirstOrDefaultAsync(t => t.Id == id, ct).ConfigureAwait(false) : await q.OrderBy(t => t.Code).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return (null, ReturnErrors.TemplateNotCertificate);
        }

        var layout = JsonNode.Parse(row.Layout.RootElement.GetRawText()) as JsonObject;
        var sources = row.FieldSources is null ? null : JsonNode.Parse(row.FieldSources.RootElement.GetRawText()) as JsonObject;
        if (ReturnRules.CheckTemplate(row.Kind, row.FileType, layout, sources) is not null)
        {
            return (null, ReturnErrors.TemplateInvalid);
        }

        var document = await templates.FindActiveAsync(layout!["documentTemplate"]!.GetValue<string>(), "en", ReturnEvents.OwnerType, companyId, ct).ConfigureAwait(false);
        return document is null || document.Kind != ReturnEvents.CertificateTemplateKind ? (null, ReturnErrors.NoDocumentTemplate) : (new CertificateTemplate(row, document), null);
    }

    /// <summary>The next employments after the cursor that have final results in the tax year and, unless regenerating, no certificate of it yet (at most <paramref name="take"/>, in id order).</summary>
    public async Task<List<Guid>> NextAsync(Guid companyId, int taxYear, Guid? employmentId, bool regenerate, Guid after, int take, CancellationToken ct) =>
        await db.Database.SqlQuery<Guid>($"""
            select distinct r.employment_id as "Value" from hrm.pay_results r
            join hrm.pay_runs run on run.id = r.pay_run_id
            where r.company_id = {companyId} and r.tax_year = {taxYear} and run.status in ('locked', 'paid', 'posted', 'closed') and run.kind not in ('held_release', 'early_salary')
              and not exists (select 1 from hrm.pay_result_reversals v where v.result_id = r.id)
              and ({employmentId}::uuid is null or r.employment_id = {employmentId})
              and r.employment_id > {after}
              and ({regenerate} or not exists (select 1 from hrm.statutory_returns s where s.employment_id = r.employment_id and s.kind = 'certificate' and s.tax_year = {taxYear}))
            order by 1 limit {take}
            """).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>Those of the employments for whom no certificate is made (<see cref="CertificateTaxCheck"/>).</summary>
    public Task<HashSet<Guid>> DifferingAsync(Guid companyId, int taxYear, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct) =>
        CertificateTaxCheck.DifferingAsync(db, companyId, taxYear, employmentIds, ct);

    /// <summary>Renders the certificate of one employee (outside any transaction: the file store commits on its own); null when the caller may not read this employee's results.</summary>
    public async Task<MadeCertificate?> RenderAsync(Guid employmentId, int taxYear, CertificateTemplate template, string? reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        var rows = await (from r in db.Set<PayResult>().AsNoTracking()
                          join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          where r.EmploymentId == employmentId && r.TaxYear == taxYear && r.CompanyId == template.Row.CompanyId && ReturnRules.FinalRunStatuses.Contains(run.Status)
                                && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                                && !Erp.Hrm.Contracts.Payroll.PayRunKinds.NotIncome.Contains(run.Kind) // S1.62b: a held-salary release passes on a result already counted; S1.82a: an early payment is provisional, the regular run reports it
                          select new { Result = r, Run = run, Period = p }).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0 || !await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, ct).ConfigureAwait(false))
        {
            return null;
        }

        foreach (var row in rows)
        {
            if (!await CanReadAsync(row.Result, ct).ConfigureAwait(false))
            {
                return null; // one result the person may not read with the salary class is enough to leave the employee out: a certificate is never partial
            }
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == employment.PersonId, ct).ConfigureAwait(false);
        var last = rows.OrderBy(r => r.Period.StartDate).Last();
        var assignment = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employmentId && a.ValidFrom <= last.Period.EndDate).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var companies = await org.FindAsync(OrgRecordKind.Company, [template.Row.CompanyId], ct).ConfigureAwait(false);
        var units = assignment is null ? [] : await org.FindAsync(OrgRecordKind.OrgUnit, [assignment.OrgUnitId], ct).ConfigureAwait(false);

        var previous = await db.Set<PreviousEmployerIncome>().AsNoTracking().Where(p => p.EmploymentId == employmentId && p.TaxYear == taxYear).ToListAsync(ct).ConfigureAwait(false);
        // S1.82a (R-2105): "already paid" is pay received early, not a deduction of the year.
        var early = await Payroll.EarlySalary.EarlySalaryLedger.TakenByResultAsync(db, [.. rows.Select(r => r.Result.Id)], ct).ConfigureAwait(false);
        var locked = await Payroll.Stages.RunLocks.AtAsync(db, [.. rows.Select(r => r.Run.Id)], ct).ConfigureAwait(false);
        var figures = ReturnRules.Figures(
            [.. rows.Select(r => new CertificateResult(r.Period.StartDate, r.Result.Gross, r.Result.Deductions - early.GetValueOrDefault(r.Result.Id), r.Result.Net + early.GetValueOrDefault(r.Result.Id), r.Result.EmployerCost, r.Result.TaxableIncomeYtd, r.Result.TaxYtd, r.Result.SeparateTaxedIncome, r.Result.SeparateTax, locked.GetValueOrDefault(r.Run.Id), r.Result.UpdatedAt))],
            [.. previous.Select(p => new PreviousEmployerLine(p.TaxableIncome, p.TaxDeducted))]);

        var resultIds = rows.Select(r => r.Result.Id).ToList();
        var byComponent = await (from l in db.Set<PayResultLine>().AsNoTracking()
                                 join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                                 where resultIds.Contains(l.ResultId) && (c.Kind == "earning" || c.Kind == "deduction")
                                 group l.Amount by new { c.Id, c.Code, c.Kind, c.PayslipOrder } into g
                                 orderby g.Key.PayslipOrder, g.Key.Code
                                 select new { g.Key.Id, g.Key.Code, g.Key.Kind, Total = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        var earlyLines = await Payroll.EarlySalary.EarlySalaryLedger.TakenByComponentAsync(db, resultIds, ct).ConfigureAwait(false);
        byComponent = [.. byComponent.Select(c => earlyLines.TryGetValue(c.Id, out var taken) ? new { c.Id, c.Code, c.Kind, Total = c.Total - taken } : c)
            .Where(c => c.Total != 0m || !earlyLines.ContainsKey(c.Id))];
        var componentNames = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == template.Row.CompanyId).ToListAsync(ct).ConfigureAwait(false);
        var nameOf = componentNames.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().NameI18n, StringComparer.Ordinal);
        List<object?> Section(string kind) => [.. byComponent.Where(c => c.Kind == kind).Select(c => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = c.Code, ["name"] = ReturnService.NameOf(nameOf.GetValueOrDefault(c.Code), "en"), ["name_ur"] = ReturnService.NameOf(nameOf.GetValueOrDefault(c.Code), "ur"), ["amount"] = c.Total,
        })];

        var groupIds = rows.Select(r => r.Period.PayGroupId).Distinct().ToList();
        var statuses = await db.Set<PayPeriod>().AsNoTracking().Where(p => groupIds.Contains(p.PayGroupId) && p.TaxYear == taxYear).Select(p => p.Status).ToListAsync(ct).ConfigureAwait(false);
        var provisional = !ReturnRules.IsClosedYear(statuses);
        var highest = await db.Set<StatutoryReturn>().AsNoTracking().Where(s => s.EmploymentId == employmentId && s.Kind == ReturnEvents.Certificate && s.TaxYear == taxYear).MaxAsync(s => (int?)s.VersionNo, ct).ConfigureAwait(false);
        var version = ReturnRules.NextVersion(highest);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        DateTime? Date(DateOnly d) => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = companies.Count > 0 ? ReturnService.NameOf(companies[0].Name, "en") : string.Empty },
            ["return"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = template.Row.Code, ["name"] = ReturnService.NameOf(template.Row.NameI18n, "en"), ["name_ur"] = ReturnService.NameOf(template.Row.NameI18n, "ur"), ["authority"] = template.Row.Authority,
                ["period_label"] = ReturnRules.CertificatePeriodLabel(taxYear), ["version"] = version, ["currency"] = last.Run.CurrencyCode, ["generated_on"] = now.UtcDateTime.Date, ["run_count"] = rows.Select(r => r.Run.Id).Distinct().Count(), ["line_count"] = 1,
            },
            ["certificate"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tax_year"] = taxYear, ["start_date"] = Date(rows.Min(r => r.Period.StartDate)), ["end_date"] = Date(rows.Max(r => r.Period.EndDate)), ["version"] = version, ["provisional"] = provisional,
                ["currency"] = last.Run.CurrencyCode, ["periods"] = figures.Periods, ["generated_on"] = now.UtcDateTime.Date,
            },
            ["employee"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["full_name"] = person is null ? string.Empty : string.Join(' ', new[] { person.FirstName, person.MiddleName, person.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))),
                ["employee_no"] = employment.EmployeeNo, ["designation"] = assignment?.Title, ["unit"] = units.Count > 0 ? ReturnService.NameOf(units[0].Name, "en") : null, ["joining_date"] = Date(employment.JoiningDate),
            },
            ["figures"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["gross"] = figures.Gross, ["deductions"] = figures.Deductions, ["net"] = figures.Net, ["taxable_income"] = figures.TaxableIncome, ["tax_deducted"] = figures.TaxDeducted,
                ["slab_taxable_income"] = figures.SlabTaxableIncome, ["slab_tax"] = figures.SlabTax, ["separate_taxed_income"] = figures.SeparateTaxedIncome, ["separate_tax"] = figures.SeparateTax,
            },
            ["previous_employer"] = new Dictionary<string, object?>(StringComparer.Ordinal) { ["taxable_income"] = figures.PreviousEmployerTaxableIncome, ["tax_deducted"] = figures.PreviousEmployerTaxDeducted },
            ["earnings"] = Section("earning"),
            ["deductions"] = Section("deduction"),
        };
        files.Prepare(id, new TemplateData(template.Row.CompanyId, values));
        try
        {
            var info = await templates.GenerateAsync(new GenerateRequest(template.Document.Id, id), ct).ConfigureAwait(false);
            if (info.FileId is not { } fileId)
            {
                throw new TemplateDocumentException(TemplateErrors.FormatNotSupported);
            }

            return new MadeCertificate(id, template.Row.CompanyId, employmentId, taxYear, version, provisional, template.Row.Code, template.Row.VersionNo, info.Id, fileId, ReturnRules.ToJson(figures, last.Run.CurrencyCode),
                [.. rows.Select(r => r.Run.Id).Distinct().Order()], string.IsNullOrWhiteSpace(reason) ? null : reason.Trim());
        }
        finally
        {
            files.Revoke(id);
        }
    }

    /// <summary>Writes the rows of the made certificates (the earlier versions stay: nothing is changed or removed).</summary>
    public async Task SaveAsync(IReadOnlyList<MadeCertificate> made, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(made);
        var now = clock.UtcNow;
        foreach (var m in made)
        {
            db.Add(new StatutoryReturn
            {
                Id = m.Id, CompanyId = m.CompanyId, ReturnCode = m.TemplateCode, PeriodLabel = ReturnRules.CertificatePeriodLabel(m.TaxYear), EmploymentId = m.EmploymentId, GeneratedDocumentId = m.DocumentId,
                SourceRunIds = m.RunIds, Kind = ReturnEvents.Certificate, TemplateCode = m.TemplateCode, TemplateVersion = m.TemplateVersion, VersionNo = m.Version, TaxYear = m.TaxYear, Provisional = m.Provisional,
                FileId = m.FileId, RowCount = 1, Figures = JsonSerializer.SerializeToDocument(m.Figures), Reason = m.Reason, CreatedAt = now, CreatedBy = actor.UserId,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<bool> CanReadAsync(PayResult result, CancellationToken ct)
    {
        if (!await scope.AllowsAsync(result, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return false;
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync([result], Source, ct).ConfigureAwait(false);
        return access.Count > 0 && access[0].Of("tax_ytd") >= FieldAccessLevel.ReadOnly && access[0].Of("gross") >= FieldAccessLevel.ReadOnly;
    }
}
