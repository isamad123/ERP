using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// Annual tax statements and certificates (slice S1.46b Build item 6; FR-HRM-CPL-05, GHR-06). HR (payroll) asks for the certificates of a tax year, for everyone or one employment, and the job
/// <c>hrm.tax_certificates_generate</c> makes them as the person who asked. An employee sees only their own, whatever the status of their employment; everybody else needs
/// <c>hrm.pay.tax_certificate.read_all</c>, the data scope of the row and the salary class of the figures. Anything else is "not found". Every file is sensitive: each download is in the access log.
/// </summary>
internal sealed class TaxCertificateService(
    HrmDbContext db,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IJobRequests jobs,
    IAttachmentReader reader,
    TaxCertificateGenerator generator,
    ReturnAccess access) : ITaxCertificateService
{
    private const int Most = 500;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> GenerateAsync(CertificateGenerateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(ReturnPermissions.CertificateGenerate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>();
        if (request.CompanyId is null || request.CompanyId == Guid.Empty)
        {
            errors["companyId"] = [ReturnErrors.CompanyRequired];
        }

        if (request.TaxYear is not { } year || year is < 1990 or > 2200)
        {
            errors["taxYear"] = [ReturnErrors.TaxYearRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        if (!await scope.AllowsActionAsync(new StatutoryReturn { CompanyId = company, EmploymentId = request.EmploymentId }, StatutoryReturnAccess.Scope, ReturnPermissions.CertificateGenerate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await ComplianceCompanies.ExistsAsync(db, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // a company of another customer is not found
        }

        var (template, error) = await generator.TemplateAsync(company, request.TemplateId, cancellationToken).ConfigureAwait(false);
        if (template is null)
        {
            return PeopleResult.Conflict(error!);
        }

        var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
        {
            ["company_id"] = company.ToString(), ["tax_year"] = request.TaxYear, ["employment_id"] = request.EmploymentId?.ToString(), ["template_id"] = template.Row.Id.ToString(),
            ["regenerate"] = request.Regenerate, ["reason"] = request.Reason,
        });
        var jobRunId = await jobs.QueueAsync(new JobRequest(ReturnEvents.CertificateJob, company, parameters, actor.UserId), null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { companyId = company, taxYear = request.TaxYear, jobRunId, regenerate = request.Regenerate });
    }

    public async Task<PeopleResult> ListAsync(CertificateListQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(ReturnPermissions.CertificateReadAll, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyActionAsync(db.Set<StatutoryReturn>().AsNoTracking().Where(r => r.Kind == ReturnEvents.Certificate), StatutoryReturnAccess.Scope, ReturnPermissions.CertificateReadAll, Source, cancellationToken).ConfigureAwait(false);
        if (query.CompanyId is { } company)
        {
            q = q.Where(r => r.CompanyId == company);
        }

        if (query.TaxYear is { } year)
        {
            q = q.Where(r => r.TaxYear == year);
        }

        if (query.EmploymentId is { } employment)
        {
            q = q.Where(r => r.EmploymentId == employment);
        }

        if (!query.IncludeSuperseded)
        {
            q = q.Where(r => !db.Set<StatutoryReturn>().Any(n => n.EmploymentId == r.EmploymentId && n.Kind == r.Kind && n.TaxYear == r.TaxYear && n.VersionNo > r.VersionNo));
        }

        var rows = await q.OrderByDescending(r => r.TaxYear).ThenBy(r => r.EmploymentId).ThenByDescending(r => r.VersionNo).Skip(Math.Max(0, query.Offset)).Take(Math.Clamp(query.Limit, 1, Most)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(StatutoryReturnAccess.Fields, StatutoryReturnAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var levels = await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false);
        var withheld = query is { CompanyId: { } ofCompany, TaxYear: { } ofYear, Offset: 0 } ? await WithheldAsync(ofCompany, ofYear, query.EmploymentId, cancellationToken).ConfigureAwait(false) : [];
        var names = await NamesAsync(rows.Select(r => r.EmploymentId).OfType<Guid>().Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        var items = rows.Select((r, i) => View(r, names.GetValueOrDefault(r.EmploymentId ?? Guid.Empty), levels.Count > i && levels[i].Of("figures") >= FieldAccessLevel.ReadOnly)).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { items, withheld });
    }

    /// <summary>The people of the company and year, whose results the caller may read, for whom no certificate is made, with the reason (S1.83b, R-2144); no amount.</summary>
    private async Task<List<object>> WithheldAsync(Guid companyId, int taxYear, Guid? employmentId, CancellationToken cancellationToken)
    {
        var differing = await CertificateTaxCheck.DifferingAsync(db, companyId, taxYear, employmentId is { } one ? [one] : null, cancellationToken).ConfigureAwait(false);
        if (differing.Count == 0)
        {
            return [];
        }

        var results = await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.TaxYear == taxYear && differing.Contains(r.EmploymentId)), PayResultAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(await results.Select(r => r.EmploymentId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return [.. names.OrderBy(n => n.Value.EmployeeNo, StringComparer.Ordinal).Take(Most)
            .Select(n => (object)new { employmentId = n.Key, employeeNo = n.Value.EmployeeNo, employeeName = n.Value.Name, reason = ReturnErrors.CertificateTaxDiffers })];
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        var user = actor.UserId;
        if (user == Guid.Empty || !await permissions.HasPermissionAsync(ReturnPermissions.OwnRead, cancellationToken).ConfigureAwait(false))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { items = Array.Empty<object>() });
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<StatutoryReturn>().AsNoTracking()
            .Where(r => r.Kind == ReturnEvents.Certificate && r.EmploymentId != null && own.Contains(r.EmploymentId.Value)
                        && !db.Set<StatutoryReturn>().Any(n => n.EmploymentId == r.EmploymentId && n.Kind == r.Kind && n.TaxYear == r.TaxYear && n.VersionNo > r.VersionNo))
            .OrderByDescending(r => r.TaxYear).ThenBy(r => r.EmploymentId).Take(Most).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(r => View(r, default, true)).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await OpenAsync(id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var names = await NamesAsync([row.EmploymentId ?? Guid.Empty], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: View(row, names.GetValueOrDefault(row.EmploymentId ?? Guid.Empty), true));
    }

    public async Task<PeopleResult> FileAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await OpenAsync(id, cancellationToken).ConfigureAwait(false);
        if (row?.FileId is not { } fileId)
        {
            return PeopleResult.NotFound;
        }

        AttachmentContent content;
        try
        {
            content = await reader.ReadAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (AttachmentUploadException e)
        {
            return PeopleResult.Conflict(e.ErrorKey);
        }

        await accessLog.RecordAsync(ReturnEvents.OwnerType, row.Id, ["file"], "export", 1, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new ReturnFile(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"tax-certificate-{row.TaxYear}-v{row.VersionNo}.pdf"), content.ContentType, content.Content));
    }

    private async Task<StatutoryReturn?> OpenAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await db.Set<StatutoryReturn>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.Kind == ReturnEvents.Certificate, cancellationToken).ConfigureAwait(false);
        return row is null || !await access.CanSeeAsync(row, cancellationToken).ConfigureAwait(false) ? null : row;
    }

    private async Task<Dictionary<Guid, (string? EmployeeNo, string Name)>> NamesAsync(List<Guid> employmentIds, CancellationToken cancellationToken) =>
        await (from e in db.Set<Employment>().AsNoTracking() join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id where employmentIds.Contains(e.Id) select new { e.Id, e.EmployeeNo, p.FirstName, p.LastName })
            .ToDictionaryAsync(x => x.Id, x => ((string?)x.EmployeeNo, (x.FirstName + " " + x.LastName).Trim()), cancellationToken).ConfigureAwait(false);

    private static object View(StatutoryReturn r, (string? EmployeeNo, string Name) who, bool withFigures) => new
    {
        r.Id, r.CompanyId, r.EmploymentId, employeeNo = who.EmployeeNo, employeeName = who.Name, r.TaxYear, r.VersionNo, r.Provisional, r.SourceRunIds, r.TemplateCode, r.TemplateVersion, r.Reason, r.CreatedAt,
        figures = withFigures && r.Figures is not null ? r.Figures.RootElement.Clone() : (JsonElement?)null,
    };
}
