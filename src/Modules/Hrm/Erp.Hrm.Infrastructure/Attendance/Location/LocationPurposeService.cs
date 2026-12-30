using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The purpose register of location data (slice S1.64c Build item 17; FR-HRM-PRV-08, -09, -13, GHR-11; R-977). The register is the customer's: the suggested rows (the data
/// categories of spec 06a section 34.2) are added as drafts marked <c>to_review</c> with no legal basis and no retention filled in, by stable code and only when missing;
/// counsel completes them before location is switched on (go-live checklist line 23). A row is marked reviewed only with its basis (database check). The sub-processors are the
/// customer's own list (setting <c>hrm.att.sub_processors</c>; none shipped). The DPIA document (template <c>location_dpia</c>) is filled from the register.
/// </summary>
internal sealed class LocationPurposeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    ISettings settings,
    ITemplateDocuments templates,
    LocationDpiaData dpia) : ILocationPurposeService
{
    public const string StatusInvalid = "errors.hrm.location_purpose.status_invalid";
    public const string TextRequired = "errors.hrm.location_purpose.text_required";
    public const string TextTooLong = "errors.hrm.location_purpose.text_too_long";
    public const string BasisRequired = "errors.hrm.location_purpose.basis_required";
    public const string RetentionInvalid = "errors.hrm.location_purpose.retention_invalid";
    public const string RolesInvalid = "errors.hrm.location_purpose.roles_invalid";
    public const string TemplateMissing = "errors.hrm.location_purpose.dpia_template_missing";
    public const string CompanyRequired = "errors.hrm.location.company_required";
    public const string DpiaCode = "location_dpia";
    public const int MaxText = 2000;

    /// <summary>
    /// The suggested rows (spec 06a section 34.2): code, what is kept and why, in plain words. Never a legal basis or a retention: those are counsel's (GHR-11, open point 4
    /// of the slice). Codes are stable; a row added once is never added again, whatever the customer changed since.
    /// </summary>
    internal static IReadOnlyList<(string Code, string Category, string Purpose)> Suggested { get; } =
    [
        ("punch_position", "Position of a phone punch (latitude, longitude, accuracy), sealed", "To check that attendance was recorded at an authorised workplace and to review exceptions"),
        ("punch_verdict", "Result of the location check of a punch (inside, outside, distance band)", "To decide whether a punch counts and to route exceptions for review"),
        ("grid_cell", "Rounded map cell of a punch position", "To show where punches happened at a coarse level and to count them by area without exact positions"),
        ("device_facts", "Phone, app version, network status and risk signals of a punch", "To detect faked positions and punches sent later, and to support a review"),
        ("exception_reason", "The employee's reason and proof files for a flagged punch", "To let the employee explain a punch outside the rules and the reviewer decide it"),
        ("task_position", "Position of a field task's event (arriving, finishing or another the company chose), sealed", "To show that the work was done at the place of the task; for companies that use field tasks"),
        ("site_boundaries", "Workplace sites and their boundaries", "To define where attendance may be recorded; not a person's data"),
        ("notice_acknowledgements", "Who acknowledged which location notice and when", "To show that employees were told before their position was taken"),
        ("field_journey", "The stops of a day (punches and task events, with site, task and result) of employees HR assigned to field journeys", "To see where assigned field staff worked on a day; no line between stops and no following between them"),
        ("evidence_access_log", "Who looked at punch positions, what the view covered and why", "To hold viewers accountable and to answer audits and data-subject requests"),
        ("work_trail", "The way of assigned employees between check-in and check-out, recorded only after they accepted the trail notice (positions, times, gaps)", "To see where assigned staff worked during a working day; for counsel to complete before trails are switched on"),
    ];

    public async Task<PeopleResult> RegisterAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.PurposesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = await db.Set<LocationPurpose>().AsNoTracking().OrderBy(p => p.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            canManage = await permissions.HasPermissionAsync(LocationPermissions.PurposesManage, cancellationToken).ConfigureAwait(false),
            missingSuggestions = Suggested.Count(s => !rows.Exists(r => r.Code == s.Code)),
            items = rows.Select(Body),
            subProcessors = await SubProcessorsAsync(cancellationToken).ConfigureAwait(false),
        });
    }

    public async Task<PeopleResult> AddSuggestedAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.PurposesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var now = clock.UtcNow;
        var added = 0;
        foreach (var (code, category, purpose) in Suggested)
        {
            added += await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into hrm.location_purposes (id, code, data_category, purpose, legal_basis, retention_months, access_roles, review_date, note, status,
                    created_at, created_by, updated_at, updated_by, row_version)
                values ({Guid.CreateVersion7(now)}, {code}, {category}, {purpose}, null, null, '[]'::jsonb, null, null, 'to_review', {now}, {actor.UserId}, {now}, {actor.UserId}, 1)
                on conflict (code) do nothing
                """, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(added > 0 ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new { added });
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, LocationPurposeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(LocationPermissions.PurposesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<LocationPurpose>().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (write.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? Text(string field, string? value, bool required)
        {
            var text = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (text is null && required)
            {
                errors[field] = [TextRequired];
            }
            else if (text is { Length: > MaxText })
            {
                errors[field] = [TextTooLong];
            }

            return text;
        }

        var category = Text("dataCategory", write.DataCategory ?? row.DataCategory, true);
        var purpose = Text("purpose", write.Purpose ?? row.Purpose, true);
        var basis = Text("legalBasis", write.LegalBasis, false);
        var note = Text("note", write.Note, false);
        var status = write.Status ?? row.Status;
        if (status is not ("to_review" or "reviewed" or "retired"))
        {
            errors["status"] = [StatusInvalid];
        }
        else if (status == "reviewed" && basis is null)
        {
            errors["legalBasis"] = [BasisRequired];
        }

        if (write.RetentionMonths is { } months && months is < 0 or > 1200)
        {
            errors["retentionMonths"] = [RetentionInvalid];
        }

        var roles = write.AccessRoles ?? [];
        if (roles.Count > 30 || roles.Any(r => string.IsNullOrWhiteSpace(r) || r.Length > 60))
        {
            errors["accessRoles"] = [RolesInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var rolesJson = JsonSerializer.Serialize(roles.Select(r => r.Trim()).Distinct(StringComparer.Ordinal).ToList());
        // Review S1.64c L3 (R-989): a reviewed row whose content changes is reviewed again by whoever marks it so in the same request (stamped anew); without that mark it
        // goes back to to_review (the request's own status), so counsel's date never covers words counsel did not see.
        var rolesChanged = row.AccessRoles is null || !JsonElement.DeepEquals(row.AccessRoles.RootElement, JsonDocument.Parse(rolesJson).RootElement); // by value: the database writes a list with blanks
        var contentChanged = row.DataCategory != category || row.Purpose != purpose || row.LegalBasis != basis || row.RetentionMonths != write.RetentionMonths
            || rolesChanged || row.ReviewDate != write.ReviewDate || row.Note != note;
        if (contentChanged && row.Status == "reviewed" && write.Status is null)
        {
            status = "to_review";
        }

        // X1 (R-3333): what employees were told is what is kept, why, how long and who may see it; a change of these makes an older notice out of date. Its basis, note and review do not.
        if (row.DataCategory != category || row.Purpose != purpose || row.RetentionMonths != write.RetentionMonths || rolesChanged)
        {
            row.ChangedAt = now;
        }

        row.DataCategory = category!;
        row.Purpose = purpose!;
        row.LegalBasis = basis;
        row.RetentionMonths = write.RetentionMonths;
        row.AccessRoles = JsonDocument.Parse(rolesJson);
        row.ReviewDate = write.ReviewDate;
        row.Note = note;
        if (status == "reviewed" && (row.Status != "reviewed" || contentChanged))
        {
            row.ReviewedAt = now;
            row.ReviewedBy = actor.UserId;
        }

        row.Status = status;
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
        row.RowVersion++;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: Body(row));
    }

    public async Task<PeopleResult> DpiaAsync(Guid? companyId, string? language, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(LocationPermissions.PurposesRead, cancellationToken).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(LocationPermissions.PurposesRead, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var lang = string.Equals(language, "ur", StringComparison.OrdinalIgnoreCase) ? "ur" : "en";
        var template = await templates.FindActiveAsync(DpiaCode, lang, LocationDpiaData.EntityType, company, cancellationToken).ConfigureAwait(false);
        if (template is null || template.ActiveVersionId is null)
        {
            return PeopleResult.Conflict(TemplateMissing);
        }

        TemplatePreview preview;
        dpia.Use(company);
        try
        {
            preview = await templates.RenderAsync(template.Id, company, cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            return PeopleResult.Conflict(ex.ErrorKey);
        }

        return preview.Pdf is null
            ? PeopleResult.Conflict(TemplateMissing)
            : new PeopleResult(PeopleOutcome.Done, Body: new RewardsFile(preview.Pdf, "location-dpia-" + lang + ".pdf"));
    }

    private async Task<IReadOnlyList<string>> SubProcessorsAsync(CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmAttSubProcessors, SettingContext.Customer, ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)] : [];
    }

    internal static object Body(LocationPurpose p) => new
    {
        id = p.Id,
        code = p.Code,
        dataCategory = p.DataCategory,
        purpose = p.Purpose,
        legalBasis = p.LegalBasis,
        retentionMonths = p.RetentionMonths,
        accessRoles = p.AccessRoles.RootElement.Clone(),
        reviewDate = p.ReviewDate,
        note = p.Note,
        status = p.Status,
        reviewedAt = p.ReviewedAt,
        reviewedBy = p.ReviewedBy,
        rowVersion = p.RowVersion,
    };
}

/// <summary>
/// The template data of the DPIA document (entity <c>hrm.location_purposes</c>, template <c>location_dpia</c>; slice S1.64c Build item 17, FR-HRM-PRV-09): the company, the
/// register's rows and the sub-processors. Loaded only for the company the purpose service is rendering (scoped), so the template editor's preview of another record
/// gets nothing.
/// </summary>
internal sealed class LocationDpiaData(HrmDbContext db, ISettings settings, IOrgStructure org) : ITemplateDataProvider
{
    public const string EntityType = "hrm.location_purposes";

    private Guid? _company;

    string ITemplateDataProvider.EntityType => EntityType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("purposes[].code", "text", TemplateFieldClasses.General),
        new("purposes[].data_category", "text", TemplateFieldClasses.General),
        new("purposes[].purpose", "text", TemplateFieldClasses.General),
        new("purposes[].legal_basis", "text", TemplateFieldClasses.General),
        new("purposes[].retention_months", "int", TemplateFieldClasses.General),
        new("purposes[].access_roles", "text", TemplateFieldClasses.General),
        new("purposes[].review_date", "date", TemplateFieldClasses.General),
        new("purposes[].status", "text", TemplateFieldClasses.General),
        new("sub_processors[]", "text", TemplateFieldClasses.General),
    ];

    public void Use(Guid companyId) => _company = companyId;

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (_company != ownerId)
        {
            return null; // rendered only by the purpose service, after its own checks
        }

        var rows = await db.Set<LocationPurpose>().AsNoTracking().Where(p => p.Status != "retired").OrderBy(p => p.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var companies = await org.FindAsync(OrgRecordKind.Company, [ownerId], cancellationToken).ConfigureAwait(false);
        var value = (await settings.GetAsync(HrmSettingKeys.HrmAttSubProcessors, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value;
        var subProcessors = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()).ToList() : [];
        return new TemplateData(ownerId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = new Dictionary<string, object?> { ["name"] = companies.Count > 0 && companies[0].Name.TryGetValue("en", out var en) ? en : string.Empty },
            ["purposes"] = rows.Select(p => new Dictionary<string, object?>
            {
                ["code"] = p.Code,
                ["data_category"] = p.DataCategory,
                ["purpose"] = p.Purpose,
                ["legal_basis"] = p.LegalBasis ?? string.Empty,
                ["retention_months"] = p.RetentionMonths,
                ["access_roles"] = string.Join(", ", p.AccessRoles.RootElement.EnumerateArray().Select(r => r.GetString())),
                ["review_date"] = p.ReviewDate?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                ["status"] = p.Status,
            }).ToList(),
            ["sub_processors"] = subProcessors,
        });
    }
}
