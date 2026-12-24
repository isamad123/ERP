using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Kernel.Application.Metadata;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Application.Generated.Cfg;
using Erp.Kernel.Domain.Generated.Cfg;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Numbering;
using Erp.Kernel.Infrastructure.Org;
using Erp.Kernel.Infrastructure.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>
/// Basic custom objects (FR-KRN-MET-10, R-1704): a customer's own fields and records. A record belongs to a company, takes its number from the numbering
/// service, and is read or written by holders of the record permission for that company and, when the object names roles, of one of those roles.
/// Every change is in the change log. No status model and no workflow hooks (wave B).
/// </summary>
public sealed partial class CustomObjectService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller, INumberAllocator numbers,
    KernelDbContext db, IDataScopeFilter scopes, IFieldAccess fields, ISensitiveAccessLog accessLog) : ICustomObjectService
{
    public const string ObjectsTable = "cfg.custom_objects";
    public const string RecordsTable = "cfg.custom_records";
    public const string Unknown = "errors.data.not_found";
    public const string Invalid = "errors.metadata.object_invalid";
    public const string Duplicate = "errors.metadata.object_duplicate";
    public const string Retired = "errors.metadata.object_retired";
    public const string FieldInvalid = "errors.metadata.object_field_invalid";
    public const string ValueInvalid = "errors.metadata.object_value_invalid";
    public const string Required = "errors.metadata.object_value_required";
    public const string Stale = "errors.data.concurrency";
    public const string Forbidden = "errors.access.forbidden";
    public const string Referenced = "errors.metadata.object_record_referenced";
    public const int MaxFields = 60;
    public const int MaxObjects = 200;
    public const int MaxOptions = 200;
    public const int MaxLabel = 200;
    private const string Reference = "reference";

    private static readonly string[] Types =
        [CustomFieldTypes.Text, CustomFieldTypes.LongText, CustomFieldTypes.Number, CustomFieldTypes.DecimalNumber, CustomFieldTypes.Date, CustomFieldTypes.Bool, CustomFieldTypes.Choice, Reference];

    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    [GeneratedRegex("^[a-z][a-z0-9_]{1,30}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,30}$")]
    private static partial Regex FieldKeyPattern();

    // ------------------------------------------------------------------ objects

    public async Task<IReadOnlyList<CustomObjectView>> ListAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(CustomObjectPermissions.Read, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ObjectsAsync(c, null, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CustomObjectView> GetAsync(string code, CancellationToken cancellationToken)
    {
        await RequireAsync(CustomObjectPermissions.Read, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ObjectAsync(c, null, code, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CustomObjectView> CreateAsync(CustomObjectWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        await RequireAllCompaniesAsync(cancellationToken).ConfigureAwait(false);
        var code = write.Code?.Trim() ?? string.Empty;
        if (!CodePattern().IsMatch(code))
        {
            throw Refused(Invalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await CheckAsync(c, tx, code, write, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext($1))", cancellationToken, ObjectsTable).ConfigureAwait(false);
        if (await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from cfg.custom_objects", cancellationToken).ConfigureAwait(false) >= MaxObjects)
        {
            throw Refused(Invalid);
        }

        var id = Guid.CreateVersion7(now);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into cfg.custom_objects (id, code, name_i18n, fields, read_roles, write_roles, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3::jsonb, $4::jsonb, $5::jsonb, $6::jsonb, 'active', $7, $8, $7, $8)
                """, cancellationToken, id, code, Text(write.Name), Text(write.Fields), Text(write.ReadRoles ?? []), Text(write.WriteRoles ?? []), now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new MetadataRefusedException(409, Duplicate);
        }

        await LogAsync(c, tx, ObjectsTable, id, null, "create", now, [("code", null, code, false), ("name_i18n", null, Text(write.Name), false), ("fields", null, Text(write.Fields), false),
            ("read_roles", null, Text(write.ReadRoles ?? []), false), ("write_roles", null, Text(write.WriteRoles ?? []), false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await ObjectAsync(c, null, code, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CustomObjectView> ChangeAsync(string code, CustomObjectWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        await RequireAllCompaniesAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from cfg.custom_objects where lower(code) = lower($1) for update", cancellationToken, code).ConfigureAwait(false);
        var before = await ObjectAsync(c, tx, code, cancellationToken).ConfigureAwait(false);
        await CheckAsync(c, tx, before.Code, write, cancellationToken).ConfigureAwait(false);
        var status = write.Status ?? before.Status;
        // A list left out of a change keeps the stored one; only an explicit empty list opens the object (review S1.74 part c1 M1).
        var readRoles = write.ReadRoles ?? before.ReadRoles;
        var writeRoles = write.WriteRoles ?? before.WriteRoles;

        // A field that records may hold keeps its key and type: nothing already stored is ever reinterpreted.
        var used = await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cfg.custom_records where object_id = $1)", cancellationToken, before.Id).ConfigureAwait(false);
        if (status is not ("active" or "retired")
            || (used && before.Fields.Any(f => !write.Fields.Any(n => n.Key == f.Key && n.Type == f.Type && n.Reference == f.Reference))))
        {
            throw Refused(Invalid);
        }

        var changed = await IdentityDb.ExecuteAsync(c, tx, """
            update cfg.custom_objects set name_i18n = $2::jsonb, fields = $3::jsonb, read_roles = $4::jsonb, write_roles = $5::jsonb, status = $6, updated_at = $7, updated_by = $8, row_version = row_version + 1
            where id = $1 and row_version = $9
            """, cancellationToken, before.Id, Text(write.Name), Text(write.Fields), Text(readRoles), Text(writeRoles), status, now, actor.UserId, write.RowVersion ?? 0).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new MetadataRefusedException(409, Stale);
        }

        await LogAsync(c, tx, ObjectsTable, before.Id, null, "update", now, [("fields", Text(before.Fields), Text(write.Fields), false),
            ("name_i18n", Text(before.Name), Text(write.Name), false), ("read_roles", Text(before.ReadRoles), Text(readRoles), false), ("write_roles", Text(before.WriteRoles), Text(writeRoles), false),
            ("status", before.Status, status, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await ObjectAsync(c, null, before.Code, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ records

    public async Task<CustomRecordPage> RecordsAsync(string code, Guid companyId, int offset, int limit, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var definition = await ObjectAsync(c, null, code, cancellationToken).ConfigureAwait(false);
        await RequireRecordAsync(c, null, definition, companyId, write: false, cancellationToken).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        var query = await scopes.ApplyAsync(db.Set<CustomRecord>().AsNoTracking().Where(r => r.ObjectId == definition.Id && r.CompanyId == companyId && !r.IsDeleted),
            CustomRecordAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(r => r.Number.Length).ThenBy(r => r.Number).Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, 200)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new CustomRecordPage(await ShownAsync(rows, "read", null, cancellationToken).ConfigureAwait(false), total);
    }

    public async Task<CustomRecordView> RecordAsync(string code, Guid id, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var definition = await ObjectAsync(c, null, code, cancellationToken).ConfigureAwait(false);
        return await FindAsync(c, null, definition, id, write: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CustomRecordView> AddRecordAsync(string code, CustomRecordWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var company = write.CompanyId ?? throw Refused(ValueInvalid);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from cfg.custom_objects where lower(code) = lower($1) for share", cancellationToken, code).ConfigureAwait(false);
        var definition = await ObjectAsync(c, tx, code, cancellationToken).ConfigureAwait(false);
        await RequireRecordAsync(c, tx, definition, company, write: true, cancellationToken).ConfigureAwait(false);
        await RequireWritableAsync(new CustomRecord { CompanyId = company, ObjectId = definition.Id }, stored: false, cancellationToken).ConfigureAwait(false);
        if (definition.Status != "active")
        {
            throw Refused(Retired);
        }

        var data = await ValuesAsync(c, tx, definition, company, write.Values, cancellationToken).ConfigureAwait(false);
        var number = await numbers.AssignOnCreateAsync(new NumberRequest(DocumentTypeRegistry.CustomPrefix + definition.Code, company, null, null), cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into cfg.custom_records (id, company_id, object_id, number, data, is_deleted, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5::jsonb, false, $6, $7, $6, $7)
            """, cancellationToken, id, company, definition.Id, number, data.ToJsonString(), now, actor.UserId).ConfigureAwait(false);
        await LogAsync(c, tx, RecordsTable, id, company, "create", now, [("number", null, number, false), ("data", null, data.ToJsonString(), false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await FindAsync(c, null, definition, id, write: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CustomRecordView> ChangeRecordAsync(string code, Guid id, CustomRecordWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from cfg.custom_objects where lower(code) = lower($1) for share", cancellationToken, code).ConfigureAwait(false);
        var definition = await ObjectAsync(c, tx, code, cancellationToken).ConfigureAwait(false);
        var before = await FindAsync(c, tx, definition, id, write: true, cancellationToken).ConfigureAwait(false);
        if (definition.Status != "active")
        {
            throw Refused(Retired);
        }

        await RequireWritableAsync(new CustomRecord { Id = id, CompanyId = before.CompanyId, ObjectId = definition.Id }, stored: true, cancellationToken).ConfigureAwait(false);
        var data = await ValuesAsync(c, tx, definition, before.CompanyId, write.Values, cancellationToken).ConfigureAwait(false);
        var changed = await IdentityDb.ExecuteAsync(c, tx, "update cfg.custom_records set data = $2::jsonb, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1 and row_version = $5 and not is_deleted",
            cancellationToken, id, data.ToJsonString(), now, actor.UserId, write.RowVersion ?? 0).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new MetadataRefusedException(409, Stale);
        }

        await LogAsync(c, tx, RecordsTable, id, before.CompanyId, "update", now, [("data", Text(before.Values), data.ToJsonString(), false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await FindAsync(c, null, definition, id, write: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveRecordAsync(string code, Guid id, long rowVersion, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select 1 from cfg.custom_objects where lower(code) = lower($1) for share", cancellationToken, code).ConfigureAwait(false);
        var definition = await ObjectAsync(c, tx, code, cancellationToken).ConfigureAwait(false);
        var before = await FindAsync(c, tx, definition, id, write: true, cancellationToken).ConfigureAwait(false);
        var changed = await IdentityDb.ExecuteAsync(c, tx, "update cfg.custom_records set is_deleted = true, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and row_version = $4 and not is_deleted",
            cancellationToken, id, now, actor.UserId, rowVersion).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new MetadataRefusedException(409, Stale);
        }

        await RequireWritableAsync(new CustomRecord { Id = id, CompanyId = before.CompanyId, ObjectId = definition.Id }, stored: true, cancellationToken).ConfigureAwait(false);

        // A record another one points at stays (review S1.74 part c1 L4); a reference takes a share lock on it, so this check cannot race one.
        if (await IdentityDb.ScalarAsync<bool>(c, tx, """
            select exists (
                select 1 from cfg.custom_records r
                join cfg.custom_objects o on o.id = r.object_id
                cross join lateral jsonb_array_elements(o.fields) f
                where not r.is_deleted and r.id <> $1 and f ->> 'type' = 'reference' and f ->> 'reference' = $2 and r.data ->> (f ->> 'key') = $3)
            """, cancellationToken, id, definition.Code, id.ToString()).ConfigureAwait(false))
        {
            throw Refused(Referenced);
        }

        await LogAsync(c, tx, RecordsTable, id, before.CompanyId, "delete", now, [("is_deleted", false, true, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ checks

    private static MetadataRefusedException Refused(string key, string? field = null) => new(400, key, field);

    private async Task RequireAsync(string permission, CancellationToken ct)
    {
        if (!await caller.HoldsAsync(permission, ct).ConfigureAwait(false))
        {
            throw new MetadataRefusedException(403, Forbidden);
        }
    }

    /// <summary>A definition applies to every company, so changing one needs the right for all of them.</summary>
    private async Task RequireAllCompaniesAsync(CancellationToken ct)
    {
        if (!await caller.CoversCompanyAsync(CustomObjectPermissions.Manage, null, ct).ConfigureAwait(false))
        {
            throw new MetadataRefusedException(403, Forbidden);
        }
    }

    private async Task RequireRecordAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CustomObjectView definition, Guid companyId, bool write, CancellationToken ct)
    {
        var permission = write ? CustomObjectPermissions.RecordsWrite : CustomObjectPermissions.RecordsRead;
        var roles = write ? definition.WriteRoles : definition.ReadRoles;
        if (!await caller.CoversCompanyAsync(permission, companyId, ct).ConfigureAwait(false)
            || (roles.Count > 0 && !await HoldsRoleAsync(c, tx, roles, companyId, clock.UtcNow, actor.UserId, ct).ConfigureAwait(false)))
        {
            throw new MetadataRefusedException(403, Forbidden);
        }
    }

    internal static async Task<bool> HoldsRoleAsync(NpgsqlConnection c, NpgsqlTransaction? tx, IReadOnlyList<string> roles, Guid companyId, DateTimeOffset now, Guid userId, CancellationToken ct)
    {
        var own = tx is null ? await c.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        try
        {
            var work = new WorkflowWork(c, tx ?? own!, now, userId);
            foreach (var code in roles)
            {
                if (await ApproverResolution.RoleIdAsync(work, code, ct).ConfigureAwait(false) is { } role
                    && (await ApproverResolution.RoleHoldersAsync(work, role, companyId, ApproverResolution.Today(work), ct).ConfigureAwait(false)).Contains(userId))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task CheckAsync(NpgsqlConnection c, NpgsqlTransaction tx, string code, CustomObjectWrite write, CancellationToken ct)
    {
        if (write.Name is null || !Labelled(write.Name) || write.Fields is null || write.Fields.Count is 0 or > MaxFields || write.Fields.Any(f => f is null)
            || write.Fields.Select(f => f.Key).Distinct(StringComparer.Ordinal).Count() != write.Fields.Count)
        {
            throw Refused(Invalid);
        }

        foreach (var field in write.Fields)
        {
            if (field.Key is null || !FieldKeyPattern().IsMatch(field.Key) || !Types.Contains(field.Type, StringComparer.Ordinal)
                || field.Label is null || !Labelled(field.Label)
                || (field.Options is { } options && (options.Count > MaxOptions || options.Any(o => o is null || string.IsNullOrWhiteSpace(o.Code) || o.Code.Length > MaxLabel)
                    || options.Select(o => o.Code).Distinct(StringComparer.Ordinal).Count() != options.Count))
                || (field.Type == CustomFieldTypes.Choice) != (field.Options is { Count: > 0 })
                || (field.Type == Reference) != !string.IsNullOrWhiteSpace(field.Reference)
                || (field.Type != Reference && CustomFieldRules.NormalizeValidation(field.Type, field.Settings).ErrorKey is not null))
            {
                throw Refused(FieldInvalid, field.Key);
            }

            if (field.Type == Reference && field.Reference != code
                && !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from cfg.custom_objects where code = $1 and status = 'active')", ct, field.Reference!).ConfigureAwait(false))
            {
                throw Refused(FieldInvalid, field.Key);
            }
        }

        foreach (var role in (write.ReadRoles ?? []).Concat(write.WriteRoles ?? []))
        {
            if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.roles where code = $1 and not is_deleted)", ct, role).ConfigureAwait(false))
            {
                throw Refused(Invalid);
            }
        }
    }

    private static bool Labelled(Dictionary<string, string> label) =>
        label.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en) && label.All(l => l.Key is "en" or "ur" && l.Value is { Length: <= MaxLabel });

    private static async Task<JsonObject> ValuesAsync(NpgsqlConnection c, NpgsqlTransaction tx, CustomObjectView definition, Guid company, Dictionary<string, JsonElement>? values, CancellationToken ct)
    {
        values ??= [];
        if (values.Keys.Any(k => !definition.Fields.Any(f => f.Key == k)))
        {
            throw Refused(ValueInvalid);
        }

        var stored = new JsonObject();
        foreach (var field in definition.Fields)
        {
            var given = values.TryGetValue(field.Key, out var value) && !CustomFieldRules.IsEmpty(value);
            if (!given)
            {
                if (field.Required)
                {
                    throw Refused(Required, field.Key);
                }

                continue;
            }

            if (field.Type == Reference)
            {
                if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var other)
                    || !await IdentityDb.ScalarAsync<bool>(c, tx, """
                        select exists (select 1 from cfg.custom_records r join cfg.custom_objects o on o.id = r.object_id
                        where r.id = $1 and o.code = $2 and r.company_id = $3 and not r.is_deleted for share of r)
                        """, ct, other, field.Reference!, company).ConfigureAwait(false))
                {
                    throw Refused(ValueInvalid, field.Key);
                }

                stored[field.Key] = other.ToString();
                continue;
            }

            var settings = JsonSerializer.SerializeToElement(CustomFieldRules.NormalizeValidation(field.Type, field.Settings).Validation, Json);
            var options = field.Options?.Select(o => o.Code).ToHashSet(StringComparer.Ordinal);
            var result = CustomFieldRules.CheckValue(field.Type, settings, value, options);
            if (result.ErrorKey is { } error)
            {
                throw Refused(error, field.Key);
            }

            stored[field.Key] = result.Value;
        }

        return stored;
    }

    // ------------------------------------------------------------------ rows

    private static string Text<T>(T value) => JsonSerializer.Serialize(value, Json);

    private Task<int> LogAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid id, Guid? company, string action, DateTimeOffset now,
        IEnumerable<(string Field, object? Before, object? After, bool Redacted)> fields, CancellationToken ct) =>
        OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(table, id, company, action, now, actor.UserId, fields)], ct);

    private static async Task<List<CustomObjectView>> ObjectsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string? code, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select id, code, name_i18n::text, fields::text, read_roles::text, write_roles::text, status, row_version from cfg.custom_objects "
            + "where $1::text is null or lower(code) = lower($1) order by code", code is null ? DBNull.Value : code);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<CustomObjectView>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new CustomObjectView(r.GetGuid(0), r.GetString(1), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(2), Json)!,
                JsonSerializer.Deserialize<List<CustomObjectField>>(r.GetString(3), Json)!, JsonSerializer.Deserialize<List<string>>(r.GetString(4), Json)!,
                JsonSerializer.Deserialize<List<string>>(r.GetString(5), Json)!, r.GetString(6), r.GetInt64(7)));
        }

        return list;
    }

    private static async Task<CustomObjectView> ObjectAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string code, CancellationToken ct) =>
        (await ObjectsAsync(c, tx, code, ct).ConfigureAwait(false)).FirstOrDefault() ?? throw new MetadataRefusedException(404, Unknown);

    private static async Task<List<CustomRecordView>> ReadRecordsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string where, CancellationToken ct, params object[] args)
    {
        await using var command = IdentityDb.Command(c, tx, "select id, company_id, number, data::text, row_version from cfg.custom_records " + where, args);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<CustomRecordView>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new CustomRecordView(r.GetGuid(0), r.GetGuid(1), r.GetString(2), JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(3), Json)!, r.GetInt64(4)));
        }

        return list;
    }

    private async Task<CustomRecordView> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CustomObjectView definition, Guid id, bool write, CancellationToken ct)
    {
        var found = (await ReadRecordsAsync(c, tx, "where id = $1 and object_id = $2 and not is_deleted", ct, id, definition.Id).ConfigureAwait(false)).FirstOrDefault()
            ?? throw new MetadataRefusedException(404, Unknown);
        // Somebody who may not read the record's company learns nothing about it.
        if (!await caller.CoversCompanyAsync(CustomObjectPermissions.RecordsRead, found.CompanyId, ct).ConfigureAwait(false)
            && !await caller.CoversCompanyAsync(CustomObjectPermissions.RecordsWrite, found.CompanyId, ct).ConfigureAwait(false))
        {
            throw new MetadataRefusedException(404, Unknown);
        }

        await RequireRecordAsync(c, tx, definition, found.CompanyId, write, ct).ConfigureAwait(false);
        var row = await db.Set<CustomRecord>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        var action = write ? "write" : "read";
        if (row is not null && !await scopes.AllowsAsync(row, CustomRecordAccess.Scope, action, new DbContextScopeSource(db), ct).ConfigureAwait(false))
        {
            throw new MetadataRefusedException(404, Unknown);
        }

        return row is null
            ? found // written in this transaction and not yet committed
            : (await ShownAsync([row], action, id, ct).ConfigureAwait(false))[0];
    }

    /// <summary>A new row, or a stored one, is inside the caller's data scope for writing and its values may be edited (field rules, review S1.74 part c1 M2).</summary>
    private async Task RequireWritableAsync(CustomRecord row, bool stored, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var target = stored ? await db.Set<CustomRecord>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == row.Id, ct).ConfigureAwait(false) ?? row : row;
        if (!await scopes.AllowsAsync(target, CustomRecordAccess.Scope, "write", source, ct).ConfigureAwait(false)
            || !(await fields.ForAsync(CustomRecordAccess.Fields, "write", row.CompanyId, ct).ConfigureAwait(false)).CanEdit("data"))
        {
            throw new MetadataRefusedException(403, Forbidden);
        }
    }

    /// <summary>The rows as the caller's field rules show them; classed values shown unmasked go to the access log.</summary>
    private async Task<List<CustomRecordView>> ShownAsync(List<CustomRecord> rows, string action, Guid? single, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var plan = await fields.PlanAsync(CustomRecordAccess.Fields, CustomRecordAccess.Scope, action, source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(rows, source, ct).ConfigureAwait(false);
        var list = new List<CustomRecordView>(rows.Count);
        var unmasked = false;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var level = maps[i].Of("data");
            var values = level == FieldAccessLevel.Hidden
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.Data.RootElement.GetRawText(), Json)!;
            if (level == FieldAccessLevel.Masked)
            {
                values = values.ToDictionary(v => v.Key, v => JsonSerializer.SerializeToElement(FieldShaping.Mask(JsonNode.Parse(v.Value.GetRawText())), Json));
            }

            unmasked |= level >= FieldAccessLevel.ReadOnly && values.Count > 0;
            var number = maps[i].Of("number") switch
            {
                FieldAccessLevel.Hidden => string.Empty,
                FieldAccessLevel.Masked => (string?)FieldShaping.Mask(JsonValue.Create(row.Number)) ?? string.Empty,
                _ => row.Number,
            };
            list.Add(new CustomRecordView(row.Id, row.CompanyId, number, values, row.RowVersion));
        }

        if (unmasked && CustomRecordAccess.Fields.Find("data")?.FieldClass is not null)
        {
            await accessLog.RecordAsync(RecordsTable, single, ["data"], "view", list.Count, ct).ConfigureAwait(false);
        }

        return list;
    }
}

/// <summary>A custom object's read roles also guard the change log of its records (review S1.74 part c1 H1, ruling R-1718: no role is excepted).</summary>
public sealed class CustomRecordValueGate(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller) : IRecordValueGate
{
    public string EntityType => CustomObjectService.RecordsTable;

    public async Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var refused = new HashSet<Guid>();
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var narrowed = new List<(Guid Id, Guid Company, List<string> Roles)>();
        await using (var command = IdentityDb.Command(c, null, """
            select r.id, r.company_id, o.read_roles::text from cfg.custom_records r join cfg.custom_objects o on o.id = r.object_id
            where r.id = any($1) and jsonb_array_length(o.read_roles) > 0
            """, ids.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                narrowed.Add((reader.GetGuid(0), reader.GetGuid(1), JsonSerializer.Deserialize<List<string>>(reader.GetString(2), JsonSerializerOptions.Web)!));
            }
        }

        var answers = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (id, company, roles) in narrowed)
        {
            var key = company + "|" + string.Join(',', roles);
            if (!answers.TryGetValue(key, out var may))
            {
                may = await caller.CoversCompanyAsync(CustomObjectPermissions.RecordsRead, company, cancellationToken).ConfigureAwait(false)
                    && await CustomObjectService.HoldsRoleAsync(c, null, roles, company, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
                answers[key] = may;
            }

            if (!may)
            {
                refused.Add(id);
            }
        }

        return refused;
    }
}
