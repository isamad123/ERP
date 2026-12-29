using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Forms;

/// <summary>
/// Forms and their versions (slice S1.48 Build item 1; FR-HRM-PRF-03). A form has a purpose and a chain of versions: a draft is edited as a list of blocks, publishing checks the whole
/// schema and makes the version immutable (a database trigger refuses any later change), and a change after that is a new draft, so responses started on version 1 keep version 1.
/// The generated writes of the three form tables are closed; every write is this service's.
/// </summary>
internal sealed class FormService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope) : IFormService
{
    public const string CodeRequired = "errors.hrm.form.code_required";
    public const string CodeTaken = "errors.hrm.form.code_taken";
    public const string NameRequired = "errors.hrm.form.name_required";
    public const string PurposeInvalid = "errors.hrm.form.purpose_invalid";
    public const string NotDraft = "errors.hrm.form.not_draft";
    public const string DraftOpen = "errors.hrm.form.draft_open";
    public const string Retired = "errors.hrm.form.retired";
    public const string InUse = "errors.hrm.form.in_use";

    private const int CodeLength = 40;
    private const int NameLength = 200;
    private static readonly string[] Purposes = ["appraisal", FormPurposes.ProbationReview, "goal_review", "custom"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CreateAsync(FormRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FormPermissions.Design, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [PersonService.Required] });
        }

        var now = clock.UtcNow;
        var form = new FormDefinition
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, NameI18n = JsonDocument.Parse("{}"), Purpose = string.Empty, IsActive = true,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        if (!await scope.AllowsAsync(form, FormDefinitionAccess.Scope, "design", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var errors = await ApplyAsync(form, request, creating: true, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        db.Add(form);
        db.Add(new FormVersion
        {
            Id = Guid.CreateVersion7(now), FormId = form.Id, Version = 1, Schema = JsonDocument.Parse("""{"scales":[],"blocks":[]}"""), Status = "draft",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        });
        return await SaveAsync(form, created: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid formId, FormRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (form, failure) = await LoadFormAsync(formId, tracked: true, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return failure!;
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        if (form.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (request.CompanyId is { } other && other != form.CompanyId || request.Purpose is not null && request.Purpose != form.Purpose)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(new Dictionary<string, string[]> { [request.Purpose is not null ? "purpose" : "companyId"] = [PersonService.CannotClear] });
        }

        var errors = await ApplyAsync(form, request, creating: false, cancellationToken).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        EmploymentApplier.Bump(form, clock.UtcNow, actor.UserId);
        return await SaveAsync(form, created: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DetailAsync(Guid formId, CancellationToken cancellationToken)
    {
        var (form, failure) = await LoadFormAsync(formId, tracked: false, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return failure!;
        }

        var versions = await db.Set<FormVersion>().AsNoTracking().Where(v => v.FormId == formId).OrderBy(v => v.Version).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            id = form.Id, companyId = form.CompanyId, code = form.Code, nameI18n = form.NameI18n.RootElement.Clone(), purpose = form.Purpose, isActive = form.IsActive,
            activeVersionId = form.ActiveVersionId, rowVersion = form.RowVersion,
            versions = versions.Select(v => new { id = v.Id, version = v.Version, status = v.Status, schema = v.Schema.RootElement.Clone(), rowVersion = v.RowVersion }).ToList(),
        });
    }

    public async Task<PeopleResult> NewVersionAsync(Guid formId, CancellationToken cancellationToken)
    {
        var (form, failure) = await LoadFormAsync(formId, tracked: false, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return failure!;
        }

        if (!form.IsActive)
        {
            return PeopleResult.Conflict(Retired);
        }

        var versions = await db.Set<FormVersion>().AsNoTracking().Where(v => v.FormId == formId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (versions.Any(v => v.Status == "draft"))
        {
            return PeopleResult.Conflict(DraftOpen);
        }

        var latest = versions.OrderByDescending(v => v.Version).First();
        var now = clock.UtcNow;
        var next = new FormVersion
        {
            Id = Guid.CreateVersion7(now), FormId = formId, Version = latest.Version + 1, Schema = JsonDocument.Parse(latest.Schema.RootElement.GetRawText()), Status = "draft",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(next);
        return await SaveVersionAsync(next, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SaveSchemaAsync(Guid versionId, FormSchemaRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (version, failure) = await LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return failure!;
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        if (version.Status != "draft")
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(NotDraft);
        }

        if (version.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        // A draft may still be empty; everything else must already be sound, so the builder never keeps a schema that cannot be completed.
        var (_, issues) = FormRules.ParseSchema(request.Schema);
        var real = issues.Where(i => i.Key != FormIssues.NoBlocks).ToList();
        if (real.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(IssuesToFields(real));
        }

        version.Schema = JsonDocument.Parse(request.Schema.GetRawText());
        EmploymentApplier.Bump(version, clock.UtcNow, actor.UserId);
        return await SaveVersionAsync(version, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PublishAsync(Guid versionId, CancellationToken cancellationToken)
    {
        var (version, failure) = await LoadVersionAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return failure!;
        }

        if (version.Status != "draft")
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(NotDraft);
        }

        var (schema, issues) = FormRules.ParseSchema(version.Schema.RootElement);
        if (schema is null)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(IssuesToFields(issues));
        }

        var form = await db.Set<FormDefinition>().FirstAsync(f => f.Id == version.FormId, cancellationToken).ConfigureAwait(false);
        if (!form.IsActive)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Retired);
        }

        var now = clock.UtcNow;
        var previous = await db.Set<FormVersion>().Where(v => v.FormId == form.Id && v.Status == "active").ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var old in previous)
        {
            old.Status = "retired";
            EmploymentApplier.Bump(old, now, actor.UserId);
        }

        version.Status = "active";
        EmploymentApplier.Bump(version, now, actor.UserId);
        form.ActiveVersionId = version.Id;
        EmploymentApplier.Bump(form, now, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = version.Id, formId = form.Id, version = version.Version, status = version.Status, rowVersion = version.RowVersion });
    }

    public async Task<PeopleResult> RetireAsync(Guid formId, CancellationToken cancellationToken)
    {
        var (form, failure) = await LoadFormAsync(formId, tracked: true, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return failure!;
        }

        // A probation policy that names the form would leave every open review of the company without one (R-3708): the policy is put right first.
        if (form.Purpose == FormPurposes.ProbationReview && await PoliciesNamingAsync(form, cancellationToken).ConfigureAwait(false) is { Count: > 0 } named)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(InUse, new Dictionary<string, object?> { ["policies"] = named });
        }

        form.IsActive = false;
        EmploymentApplier.Bump(form, clock.UtcNow, actor.UserId);
        return await SaveAsync(form, created: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The codes of the company's probation policies whose version in force, or one that starts later, names this form.</summary>
    private async Task<List<string>> PoliciesNamingAsync(FormDefinition form, CancellationToken ct)
    {
        var yesterday = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(-1); // every company's today is after it
        var versions = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                              join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                              where p.CompanyId == form.CompanyId && p.PolicyType == ProbationPolicy.Type && p.IsActive && !p.IsDeleted && v.Status != "draft" && (v.ValidTo == null || v.ValidTo > yesterday)
                              select new { p.Code, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        return [.. versions.Where(v => ProbationPolicy.ReviewForm(v.Parameters.RootElement) == form.Code).Select(v => v.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    public async Task<PeopleResult> PreviewAsync(Guid versionId, IReadOnlyList<string>? roles, CancellationToken cancellationToken)
    {
        var version = await db.Set<FormVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return PeopleResult.NotFound;
        }

        var form = await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == version.FormId && !f.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (form is null)
        {
            return PeopleResult.NotFound;
        }

        var designs = await permissions.HasPermissionAsync(FormPermissions.Design, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(form, FormDefinitionAccess.Scope, "design", Source, cancellationToken).ConfigureAwait(false);
        if (!designs && !await permissions.HasPermissionAsync(FormPermissions.Respond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!designs && (version.Status == "draft" || !await scope.AllowsAsync(new FormResponse { CompanyId = form.CompanyId, SubjectEmploymentId = Guid.Empty }, FormResponseAccess.Scope, "respond", Source, cancellationToken).ConfigureAwait(false)
            && !await OwnEmploymentInCompanyAsync(form.CompanyId, cancellationToken).ConfigureAwait(false)))
        {
            // A responder reads only a published version of a form of a company they work in.
            return PeopleResult.NotFound;
        }

        // Designers may look as any role (the preview of the screen); everyone else sees only their own: an employee never reads a manager's section.
        var asRoles = designs && roles is { Count: > 0 } ? [.. roles.Where(r => FormRoles.All.Contains(r)).Distinct()] : designs ? [.. FormRoles.All] : new List<string> { FormRoles.Employee };
        var (schema, _) = FormRules.ParseSchema(version.Schema.RootElement);
        if (schema is null)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = version.Id, formId = form.Id, version = version.Version, status = version.Status, roles = asRoles, scales = Array.Empty<object>(), blocks = Array.Empty<object>() });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: View(form, version, schema, asRoles));
    }

    internal static object View(FormDefinition form, FormVersion version, FormSchemaDocument schema, IReadOnlyCollection<string> roles) => new
    {
        id = version.Id, formId = form.Id, code = form.Code, nameI18n = form.NameI18n.RootElement.Clone(), purpose = form.Purpose, version = version.Version, status = version.Status, roles,
        scales = schema.Scales.Select(s => new { code = s.Code, name = s.Name, min = s.Min, max = s.Max }).ToList(),
        blocks = FormRules.Visible(schema, roles).Select(b => new
        {
            id = b.Id, kind = b.Kind, label = b.Label, help = b.Help, mandatory = b.Mandatory, access = b.Access, scale = b.Scale, weight = b.Weight, min = b.Min, max = b.Max,
            options = b.Options.Select(o => new { code = o.Code, label = o.Label }).ToList(),
        }).ToList(),
    };

    private async Task<bool> OwnEmploymentInCompanyAsync(Guid companyId, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.UserRef == actor.UserId && e.CompanyId == companyId, ct).ConfigureAwait(false);

    private static Dictionary<string, string[]> IssuesToFields(IEnumerable<FormIssue> issues) =>
        issues.GroupBy(i => i.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(i => i.Key).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    private async Task<(FormDefinition? Form, PeopleResult? Failure)> LoadFormAsync(Guid formId, bool tracked, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Design, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var query = tracked ? db.Set<FormDefinition>() : db.Set<FormDefinition>().AsNoTracking();
        var form = await query.FirstOrDefaultAsync(f => f.Id == formId && !f.IsDeleted, ct).ConfigureAwait(false);
        if (form is null || !await scope.AllowsAsync(form, FormDefinitionAccess.Scope, "design", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return (form, null);
    }

    private async Task<(FormVersion? Version, PeopleResult? Failure)> LoadVersionAsync(Guid versionId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Design, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var version = await db.Set<FormVersion>().FirstOrDefaultAsync(v => v.Id == versionId, ct).ConfigureAwait(false);
        var form = version is null ? null : await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == version.FormId && !f.IsDeleted, ct).ConfigureAwait(false);
        if (version is null || form is null || !await scope.AllowsAsync(form, FormDefinitionAccess.Scope, "design", Source, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.NotFound);
        }

        return (version, null);
    }

    private async Task<Dictionary<string, string[]>> ApplyAsync(FormDefinition form, FormRequest r, bool creating, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (creating || r.Code is not null)
        {
            var code = r.Code?.Trim();
            if (string.IsNullOrEmpty(code))
            {
                errors["code"] = [CodeRequired];
            }
            else if (code.Length > CodeLength)
            {
                errors["code"] = [PersonService.TooLong];
            }
            else if ((await db.Set<FormDefinition>().AsNoTracking().Where(f => f.CompanyId == form.CompanyId && f.Id != form.Id && !f.IsDeleted).Select(f => f.Code).ToListAsync(ct).ConfigureAwait(false))
                .Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            {
                errors["code"] = [CodeTaken];
            }
            else
            {
                form.Code = code;
            }
        }

        if (creating || r.NameI18n is not null)
        {
            var names = (r.NameI18n ?? new Dictionary<string, string>()).Select(n => (Key: n.Key.Trim().ToLowerInvariant(), Value: n.Value?.Trim() ?? string.Empty)).Where(n => n.Value.Length > 0).ToList();
            if (names.Count == 0 || names.Any(n => n.Key.Length is < 2 or > 5))
            {
                errors["nameI18n"] = [NameRequired];
            }
            else if (names.Any(n => n.Value.Length > NameLength))
            {
                errors["nameI18n"] = [PersonService.TooLong];
            }
            else
            {
                form.NameI18n = JsonSerializer.SerializeToDocument(names.DistinctBy(n => n.Key).ToDictionary(n => n.Key, n => n.Value));
            }
        }

        if (creating)
        {
            if (r.Purpose is null || !Purposes.Contains(r.Purpose))
            {
                errors["purpose"] = [PurposeInvalid];
            }
            else
            {
                form.Purpose = r.Purpose;
            }
        }

        return errors;
    }

    private async Task<PeopleResult> SaveAsync(FormDefinition form, bool created, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(created ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new
        {
            id = form.Id, companyId = form.CompanyId, code = form.Code, purpose = form.Purpose, isActive = form.IsActive, activeVersionId = form.ActiveVersionId, rowVersion = form.RowVersion,
        });
    }

    private async Task<PeopleResult> SaveVersionAsync(FormVersion version, PeopleOutcome outcome, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(outcome, Body: new { id = version.Id, formId = version.FormId, version = version.Version, status = version.Status, rowVersion = version.RowVersion });
    }
}
