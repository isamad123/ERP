using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// Register and return templates (slice S1.46a Build items 2 and 3; FR-HRM-CPL-02, CPL-04, POL-04, POL-06): data only, never an official layout in code. A customer makes register templates (the
/// neutral muster roll and wage register choose their columns from a fixed catalogue); returns and certificates arrive through a pack (pack object <c>statutory_return_template</c>) and are generated
/// by part b. A template's version number grows with each change; a pack template the customer changes keeps the customer's value on a pack upgrade (the installer's diff view). Templates are retired,
/// never deleted.
/// </summary>
internal sealed class ReturnTemplateService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope) : IReturnTemplateService
{
    private const int Most = 500;
    private const string Concurrency = PersonService.Concurrency;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(string? kind, bool includeInactive, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<StatutoryReturnTemplate>().AsNoTracking(), StatutoryReturnTemplateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(kind))
        {
            q = q.Where(t => t.Kind == kind);
        }

        if (!includeInactive)
        {
            q = q.Where(t => t.IsActive);
        }

        var rows = await q.OrderBy(t => t.CompanyId).ThenBy(t => t.Kind).ThenBy(t => t.Code).Take(Most).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(View).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<StatutoryReturnTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null || !await scope.AllowsAsync(row, StatutoryReturnTemplateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            ? PeopleResult.NotFound
            : new PeopleResult(PeopleOutcome.Done, Body: View(row));
    }

    public async Task<PeopleResult> CreateAsync(ReturnTemplateWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = Check(request, isNew: true);
        if (request.CompanyId is not { } companyId || companyId == Guid.Empty)
        {
            errors["companyId"] = [ComplianceErrors.CompanyRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var row = new StatutoryReturnTemplate
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = request.CompanyId!.Value,
            Code = request.Code!.Trim(),
            Kind = ComplianceKinds.Register,
            Source = "tenant",
            VersionNo = 1,
            IsActive = true,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(row, StatutoryReturnTemplateAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!await ComplianceCompanies.ExistsAsync(db, row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [ComplianceErrors.CompanyRequired] });
        }

        if (await db.Set<StatutoryReturnTemplate>().AsNoTracking().AnyAsync(t => t.CompanyId == row.CompanyId && EF.Functions.ILike(t.Code, ComplianceRules.Like(row.Code)), cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [ComplianceErrors.CodeTaken] });
        }

        Fill(row, request, now);
        db.Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, ReturnTemplateWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await db.Set<StatutoryReturnTemplate>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, StatutoryReturnTemplateAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }

        if (row.Kind != ComplianceKinds.Register)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ComplianceErrors.PackTemplateLocked); // returns and certificates are the pack's (part b); a customer changes registers
        }

        var errors = Check(request, isNew: false);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        Fill(row, request, now);
        row.VersionNo++;
        EmploymentApplier.Bump(row, now, actor.UserId);
        return await SaveAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompliancePermissions.TemplatesDelete, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<StatutoryReturnTemplate>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, StatutoryReturnTemplateAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.IsActive)
        {
            row.IsActive = false;
            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        }

        return await SaveAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private static Dictionary<string, string[]> Check(ReturnTemplateWrite r, bool isNew)
    {
        var errors = new Dictionary<string, string[]>();
        if (isNew && (string.IsNullOrWhiteSpace(r.Code) || r.Code.Trim() != r.Code || !System.Text.RegularExpressions.Regex.IsMatch(r.Code, "^[A-Za-z0-9_.-]{1,40}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))))
        {
            errors["code"] = [ComplianceErrors.CodeRequired];
        }

        if (r.Name is null || !r.Name.TryGetValue("en", out var en) || string.IsNullOrWhiteSpace(en) || r.Name.Values.Any(v => v.Length > 200))
        {
            errors["name"] = [ComplianceErrors.NameRequired];
        }

        if (r.Kind is not null && r.Kind != ComplianceKinds.Register)
        {
            errors["kind"] = [ComplianceErrors.KindInvalid];
        }

        if (r.RegisterKind is not { } kind || !ComplianceRules.RegisterKinds.Contains(kind, StringComparer.Ordinal))
        {
            errors["registerKind"] = [ComplianceErrors.UnknownRegister];
        }

        if (r.FileType is not ("csv" or "xlsx"))
        {
            errors["fileType"] = [ComplianceErrors.FileTypeInvalid]; // the export engine writes CSV and Excel; a PDF register is part of an official format
        }

        if (r.Authority is { Length: > 200 })
        {
            errors["authority"] = ["errors.data.invalid_request"];
        }

        var layout = CheckLayout(r.RegisterKind, r.Layout);
        if (layout is not null)
        {
            errors["layout"] = [layout];
        }

        return errors;
    }

    /// <summary>The layout of a register: <c>{"columns": [{"field", "label": {"en", "ur"}}]}</c> with fields from the register's catalogue, none twice, an English label; the error key or null.</summary>
    internal static string? CheckLayout(string? registerKind, JsonElement? layout)
    {
        if (registerKind is null || layout is not { ValueKind: JsonValueKind.Object } l || !l.TryGetProperty("columns", out var columns) || columns.ValueKind != JsonValueKind.Array
            || columns.GetArrayLength() is 0 or > ComplianceRules.MostColumns || l.EnumerateObject().Any(p => p.Name != "columns"))
        {
            return ComplianceErrors.ColumnsInvalid;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in columns.EnumerateArray())
        {
            if (column.ValueKind != JsonValueKind.Object || column.EnumerateObject().Any(p => p.Name is not ("field" or "label"))
                || !column.TryGetProperty("field", out var f) || f.ValueKind != JsonValueKind.String || !seen.Add(f.GetString()!)
                || !column.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.Object
                || !label.TryGetProperty("en", out var en) || en.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(en.GetString())
                || label.EnumerateObject().Any(p => p.Value.ValueKind != JsonValueKind.String || p.Value.GetString()!.Length > 100))
            {
                return ComplianceErrors.ColumnsInvalid;
            }

            if (!ComplianceRules.KnownColumn(registerKind, f.GetString()!))
            {
                return ComplianceErrors.ColumnUnknown;
            }
        }

        return null;
    }

    private void Fill(StatutoryReturnTemplate row, ReturnTemplateWrite r, DateTimeOffset now)
    {
        row.NameI18n = JsonSerializer.SerializeToDocument(r.Name!.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value.Trim()));
        row.RegisterKind = r.RegisterKind;
        row.Authority = string.IsNullOrWhiteSpace(r.Authority) ? null : r.Authority.Trim();
        row.FileType = r.FileType!;
        row.Layout = JsonSerializer.SerializeToDocument(r.Layout!.Value);
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
    }

    private async Task<PeopleResult> SaveAsync(StatutoryReturnTemplate row, PeopleOutcome outcome, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }

        var id = row.Id;
        db.ChangeTracker.Clear();
        return new PeopleResult(outcome, Body: View(await db.Set<StatutoryReturnTemplate>().AsNoTracking().FirstAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false)));
    }

    internal static object View(StatutoryReturnTemplate t) => new
    {
        t.Id,
        t.CompanyId,
        t.Code,
        name = ComplianceService.Names(t.NameI18n),
        t.Kind,
        t.RegisterKind,
        t.Authority,
        t.FileType,
        layout = t.Layout.RootElement.Clone(),
        t.Source,
        t.VersionNo,
        t.IsActive,
        t.RowVersion,
    };
}

/// <summary>The kinds of a template (hrm.statutory_return_templates.kind).</summary>
public static class ComplianceKinds
{
    public const string Register = "register";
    public const string Return = "return";
    public const string Certificate = "certificate";
}
