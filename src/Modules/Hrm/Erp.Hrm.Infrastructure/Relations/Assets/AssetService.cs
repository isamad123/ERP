using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

/// <summary>
/// Asset custody, bookable resources and consumables (slice S1.72d; FR-HRM-AST-01 to -06). An asset is registered with a sealed serial and a recovery value (read only with
/// <c>hrm.assets.read_value</c>, every read logged); it is issued to a current employment, acknowledged by the employee, and returned with its condition. Its history is its
/// issues and returns, which are never deleted. <b>Nothing here deducts anything</b>: an asset still out when someone leaves is an open clearance item, and HR approves any recovery
/// as a line of the settlement (R-1561). Bookings of one resource never overlap (database exclusion constraint). Entitlements are the company's own data.
/// </summary>
internal sealed partial class AssetService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IFieldEncryptorProvider keys,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog) : IAssetService
{
    public const string CodeInvalid = "errors.hrm.asset.code_invalid";
    public const string NameInvalid = "errors.hrm.asset.name_invalid";
    public const string KindInvalid = "errors.hrm.asset.kind_invalid";
    public const string TypeInvalid = "errors.hrm.asset.type_invalid";
    public const string TagInvalid = "errors.hrm.asset.tag_invalid";
    public const string TagTaken = "errors.hrm.asset.tag_taken";
    public const string ConditionInvalid = "errors.hrm.asset.condition_invalid";
    public const string ValueInvalid = "errors.hrm.asset.value_invalid";
    /// <summary>Somebody else changed the same row first (R-2850).</summary>
    public const string ChangedMeanwhile = PersonService.Concurrency;
    public const string NotInStock = "errors.hrm.asset.not_in_stock";
    public const string EmploymentInvalid = "errors.hrm.asset.employment_invalid";
    public const string DateInvalid = "errors.hrm.asset.date_invalid";
    public const string NotIssued = "errors.hrm.asset.not_issued";
    public const string InUse = "errors.hrm.asset.in_use";
    public const string Retired = "errors.hrm.asset.retired";
    public const string AlreadyAcknowledged = "errors.hrm.asset.already_acknowledged";
    public const string ReturnAlreadyAsked = "errors.hrm.asset.return_already_asked"; // S1.71c
    public const string NoteTooLong = "errors.hrm.asset.note_too_long"; // S1.71c
    public const string NoAckNeeded = "errors.hrm.asset.no_ack_needed";
    public const string PeriodInvalid = "errors.hrm.asset.period_invalid";
    public const string BookingConflict = "errors.hrm.asset.booking_conflict";
    public const string NotBooked = "errors.hrm.asset.not_booked";
    public const string EntitlementInvalid = "errors.hrm.asset.entitlement_invalid";
    public const string NoEntitlement = "errors.hrm.asset.no_entitlement";
    public const string NotDue = "errors.hrm.asset.not_due";
    public const string QuantityInvalid = "errors.hrm.asset.quantity_invalid";
    public const string ImportInvalid = "errors.hrm.asset.import_invalid";

    public static readonly string[] Conditions = ["new", "good", "fair", "poor"];
    public static readonly string[] Kinds = ["asset", "resource", "consumable"];
    public const int MaxImport = 1000;

    private static readonly string[] Current = ["active", "on_notice"];

    private DateTimeOffset Now() => new(clock.UtcNow.UtcTicks / 10 * 10, TimeSpan.Zero);

    private async Task<bool> MayAsync(string permission, CancellationToken ct) => await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false);

    private async Task<bool> StaffAsync(CancellationToken ct) =>
        await MayAsync(AssetPermissions.Manage, ct).ConfigureAwait(false) || await MayAsync(AssetPermissions.Issue, ct).ConfigureAwait(false);

    private static readonly string[] Staff = [AssetPermissions.Manage, AssetPermissions.Issue];
    private static readonly string[] Booking = [AssetPermissions.Book, .. Staff];

    /// <summary>Whether one of the rights is held for this company: a right given for another company does not count here (S1.84c, R-2600).</summary>
    private async Task<bool> MayInAsync(Guid company, CancellationToken ct, params string[] rights)
    {
        foreach (var right in rights)
        {
            if (await caller.CoversCompanyAsync(right, company, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<Employment?> OwnAsync(CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && Current.Contains(e.Status)).OrderBy(e => e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <summary>The company asked for, or the person's own, when one of the rights is held for it.</summary>
    private async Task<Guid?> CompanyAsync(Guid? asked, CancellationToken ct, params string[] rights)
    {
        var company = asked ?? (await OwnAsync(ct).ConfigureAwait(false))?.CompanyId;
        return company is { } c && await MayInAsync(c, ct, rights).ConfigureAwait(false) && await CaseTypeService.CompanyExistsAsync(db, c, ct).ConfigureAwait(false) ? c : null;
    }

    private async Task<DateOnly> TodayAsync(Guid company, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now(), zone).DateTime);
    }

    private static PeopleResult Done(object body) => new(PeopleOutcome.Done, Body: body);

    private static PeopleResult Created(object body) => new(PeopleOutcome.Created, Body: body);

    private static string? Code(string? raw)
    {
        var code = raw?.Trim();
        return code is { Length: > 0 and <= 60 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? code : null;
    }

    private static string? Text(string? raw, int max) => raw?.Trim() is { Length: > 0 } t && t.Length <= max ? t : null;

    private static bool NameOk(IReadOnlyDictionary<string, string>? name) =>
        name is not null && name.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) && en.Length <= 200 && name.Values.All(v => v.Length <= 200);

    private static JsonDocument NameJson(IReadOnlyDictionary<string, string> name) =>
        JsonSerializer.SerializeToDocument(name.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim()));

    private static Dictionary<string, string> Names(JsonDocument name) => Policies.PolicyAttributeReader.Names(name);

    // ================================================================== types (item 21)

    public async Task<PeopleResult> TypesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CompanyAsync(companyId, cancellationToken, Staff).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>());
        }

        var rows = await db.Set<AssetType>().AsNoTracking().Where(t => t.CompanyId == company).OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(t => new { t.Id, t.CompanyId, t.Code, Name = Names(t.NameI18n), t.Kind, t.RequiresAck, t.Status, t.RowVersion }));
    }

    public async Task<PeopleResult> CreateTypeAsync(AssetTypeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (Code(write.Code) is not { } code)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!NameOk(write.Name))
        {
            return PeopleResult.Invalid(NameInvalid);
        }

        if (write.Kind is null || !Kinds.Contains(write.Kind))
        {
            return PeopleResult.Invalid(KindInvalid);
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        if (await db.Set<AssetType>().AnyAsync(t => t.CompanyId == company && t.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeInvalid);
        }

        var now = Now();
        var row = new AssetType
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Code = code, NameI18n = NameJson(write.Name!), Kind = write.Kind, RequiresAck = write.RequiresAck ?? false, Status = "active",
            RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Code, row.Kind, row.RequiresAck, row.Status });
    }

    public async Task<PeopleResult> RetireTypeAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<AssetType>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayInAsync(row.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "active")
        {
            if (await db.Set<Asset>().AnyAsync(a => a.AssetTypeId == id && a.Status != "retired", cancellationToken).ConfigureAwait(false)
                || await db.Set<Resource>().AnyAsync(r => r.AssetTypeId == id && r.Status == "active", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(InUse); // a type still in use is retired after its assets are
            }

            row.Status = "retired";
            EmploymentApplier.Bump(row, Now(), actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Done(new { row.Id, row.Status });
    }

    /// <summary>Saves, or answers false when somebody else changed one of the rows since they were read (S1.93, R-2850); nothing is written then.</summary>
    private async Task<bool> SavedAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException || e.InnerException is PostgresException { ConstraintName: "uq_asset_returns_asset_issue_id" })
        {
            db.ChangeTracker.Clear(); // an asset is taken back once: the database refuses the second return
            return false;
        }
    }
}
