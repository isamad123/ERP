using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance.Returns;

/// <summary>
/// The data of the return or certificate the generator is making a document for right now (slice S1.46b): only these are loaded by the template data and only the generator may add a file to them. The
/// generator checks the caller's rights and data scope before it prepares anything; the template service then logs a rendering that uses salary-class fields and needs <c>doc.templates.generate_salary</c>.
/// </summary>
internal sealed class ReturnFiles
{
    private readonly Dictionary<Guid, TemplateData> _prepared = [];

    public void Prepare(Guid id, TemplateData data) => _prepared[id] = data;

    public void Revoke(Guid id) => _prepared.Remove(id);

    public TemplateData? Prepared(Guid id) => _prepared.GetValueOrDefault(id);
}

/// <summary>
/// Who may see a return or a certificate (FR-HRM-CPL-05, GHR-06, FR-HRM-SSP-01): an employee only the certificates of their own employments (whatever the status of the employment), everybody
/// else <c>hrm.statutory_returns.read</c> for a return, or <c>hrm.pay.tax_certificate.read_all</c> for a certificate, with the data scope of the row and, for a certificate, the salary field class of its
/// figures. Anything else is "not found", so the existence of a document is not told.
/// </summary>
internal sealed class ReturnAccess(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields)
{
    private DbContextScopeSource Source => new(db);

    public async Task<bool> IsOwnAsync(Guid? employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        return employmentId is { } id && user != Guid.Empty && await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == id && e.UserRef == user, ct).ConfigureAwait(false);
    }

    /// <summary>Own certificate, or a read_all holder within scope with the figures visible; a return needs the read permission and the scope.</summary>
    public async Task<bool> CanSeeAsync(StatutoryReturn row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.Kind == ReturnEvents.Certificate)
        {
            if (await IsOwnAsync(row.EmploymentId, ct).ConfigureAwait(false) && await permissions.HasPermissionAsync(ReturnPermissions.OwnRead, ct).ConfigureAwait(false))
            {
                return true;
            }

            if (!await permissions.HasPermissionAsync(ReturnPermissions.CertificateReadAll, ct).ConfigureAwait(false) || !await scope.AllowsActionAsync(row, StatutoryReturnAccess.Scope, ReturnPermissions.CertificateReadAll, Source, ct).ConfigureAwait(false))
            {
                return false;
            }

            var plan = await fields.PlanAsync(StatutoryReturnAccess.Fields, StatutoryReturnAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            var access = await plan.ResolveAsync([row], Source, ct).ConfigureAwait(false);
            return access.Count > 0 && access[0].Of("figures") >= FieldAccessLevel.ReadOnly;
        }

        return await permissions.HasPermissionAsync(ReturnPermissions.Read, ct).ConfigureAwait(false) && await scope.AllowsAsync(row, StatutoryReturnAccess.Scope, "read", Source, ct).ConfigureAwait(false);
    }
}

/// <summary>Files of a return or certificate (owner type <c>hrm.statutory_returns</c>): read by whoever may see the row, written only by the generator while it makes one. Stored as sensitive: each download is in the access log.</summary>
internal sealed class StatutoryReturnFileOwner(HrmDbContext db, ReturnAccess access, ReturnFiles files, IFieldAccess fields) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => ReturnEvents.OwnerType;

    /// <summary>S1.68d (R-1214): on a phone a return's or tax certificate's file is pay data, behind the payslip gate (a fresh step-up), as the certificate routes are.</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (files.Prepared(ownerId) is { } prepared)
        {
            return new AttachmentOwnerAccess(prepared.CompanyId, true, true, true);
        }

        var row = await db.Set<StatutoryReturn>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        // A certificate is one person's: their own, or read_all with the salary class. A return lists many people with their numbers: its file needs personal fields shown too (S1.84a, R-2280).
        var read = await access.CanSeeAsync(row, cancellationToken).ConfigureAwait(false)
            && (row.EmploymentId is not null || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.StatutoryReturns, StatutoryReturnAccess.Scope, "read", row, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(row.CompanyId, read, false, read);
    }
}

/// <summary>
/// The template data of a return or a certificate (entity type <c>hrm.statutory_returns</c>, kernel kinds <c>report</c> and <c>certificate</c>). The values are prepared by the generator after its own
/// checks and only those are loaded. Money is exact decimal text-safe numbers of the salary class. No layout, label or statutory text is here: a document template (customer or pack data) decides the
/// words, the columns and the Urdu blocks (AS-4, R-002).
/// </summary>
internal sealed class ReturnTemplateData(ReturnFiles files) : ITemplateDataProvider
{
    public string EntityType => ReturnEvents.OwnerType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("return.code", "text", TemplateFieldClasses.General),
        new("return.name", "text", TemplateFieldClasses.General),
        new("return.name_ur", "text", TemplateFieldClasses.General),
        new("return.authority", "text", TemplateFieldClasses.General),
        new("return.period_label", "text", TemplateFieldClasses.General),
        new("return.version", "int", TemplateFieldClasses.General),
        new("return.currency", "text", TemplateFieldClasses.General),
        new("return.generated_on", "date", TemplateFieldClasses.General),
        new("return.run_count", "int", TemplateFieldClasses.General),
        new("return.line_count", "int", TemplateFieldClasses.General),
        new("lines[].employee_no", "text", TemplateFieldClasses.General),
        new("lines[].employee_name", "text", TemplateFieldClasses.Personal),
        new("lines[].run_no", "text", TemplateFieldClasses.General),
        new("lines[].gross", "money", TemplateFieldClasses.Salary),
        new("lines[].deductions", "money", TemplateFieldClasses.Salary),
        new("lines[].net", "money", TemplateFieldClasses.Salary),
        new("lines[].employer_cost", "money", TemplateFieldClasses.Salary),
        new("lines[].components[].code", "text", TemplateFieldClasses.General),
        new("lines[].components[].name", "text", TemplateFieldClasses.General),
        new("lines[].components[].kind", "text", TemplateFieldClasses.General),
        new("lines[].components[].amount", "money", TemplateFieldClasses.Salary),
        new("lines[].scheme", "text", TemplateFieldClasses.General),
        new("lines[].purpose", "text", TemplateFieldClasses.General),
        new("lines[].share", "text", TemplateFieldClasses.General),
        new("lines[].region", "text", TemplateFieldClasses.General),
        new("lines[].base", "money", TemplateFieldClasses.Salary),
        new("lines[].rate", "rate", TemplateFieldClasses.Salary),
        new("lines[].amount", "money", TemplateFieldClasses.Salary),
        new("totals.gross", "money", TemplateFieldClasses.Salary),
        new("totals.deductions", "money", TemplateFieldClasses.Salary),
        new("totals.net", "money", TemplateFieldClasses.Salary),
        new("totals.employer_cost", "money", TemplateFieldClasses.Salary),
        new("totals.amount", "money", TemplateFieldClasses.Salary),
        new("certificate.tax_year", "int", TemplateFieldClasses.General),
        new("certificate.start_date", "date", TemplateFieldClasses.General),
        new("certificate.end_date", "date", TemplateFieldClasses.General),
        new("certificate.version", "int", TemplateFieldClasses.General),
        new("certificate.provisional", "bool", TemplateFieldClasses.General),
        new("certificate.currency", "text", TemplateFieldClasses.General),
        new("certificate.periods", "int", TemplateFieldClasses.General),
        new("certificate.generated_on", "date", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.Personal),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("employee.designation", "text", TemplateFieldClasses.General),
        new("employee.unit", "text", TemplateFieldClasses.General),
        new("employee.joining_date", "date", TemplateFieldClasses.General),
        new("figures.gross", "money", TemplateFieldClasses.Salary),
        new("figures.deductions", "money", TemplateFieldClasses.Salary),
        new("figures.net", "money", TemplateFieldClasses.Salary),
        new("figures.taxable_income", "money", TemplateFieldClasses.Salary),
        new("figures.tax_deducted", "money", TemplateFieldClasses.Salary),
        new("figures.slab_taxable_income", "money", TemplateFieldClasses.Salary),
        new("figures.slab_tax", "money", TemplateFieldClasses.Salary),
        new("figures.separate_taxed_income", "money", TemplateFieldClasses.Salary),
        new("figures.separate_tax", "money", TemplateFieldClasses.Salary),
        new("previous_employer.taxable_income", "money", TemplateFieldClasses.Salary),
        new("previous_employer.tax_deducted", "money", TemplateFieldClasses.Salary),
        new("earnings[].code", "text", TemplateFieldClasses.General),
        new("earnings[].name", "text", TemplateFieldClasses.General),
        new("earnings[].name_ur", "text", TemplateFieldClasses.General),
        new("earnings[].amount", "money", TemplateFieldClasses.Salary),
        new("deductions[].code", "text", TemplateFieldClasses.General),
        new("deductions[].name", "text", TemplateFieldClasses.General),
        new("deductions[].name_ur", "text", TemplateFieldClasses.General),
        new("deductions[].amount", "money", TemplateFieldClasses.Salary),
    ];

    public Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken) => Task.FromResult(files.Prepared(ownerId));
}
