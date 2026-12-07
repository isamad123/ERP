using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Packs;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// <c>statutory_return_template</c>: a register, return or certificate template with source <c>pack</c>, created for every company of the pack's country (slice S1.46a Build item 3, CR-102 detail; FR-HRM-CPL-04,
/// POL-04, POL-06). Key: the template's code; value <c>{"name": {"en", "ur"}, "kind": register|return|certificate, "registerKind"?, "authority"?, "fileType": csv|xlsx|pdf, "layout": {...}, "fieldSources"?: {...}}</c>.
/// A register's layout is checked against the register catalogue (so an official variant of the muster roll or wage register replaces the neutral one by being installed); a return's or certificate's layout
/// and field sources have the shape of <see cref="ReturnRules.CheckTemplate"/> (S1.46b: the code of a kernel document template and one data source; the format is the payroll and tax professional's, AS-4, R-002: no layout is shipped). A customer's change of a template is kept on a pack upgrade
/// (the installer compares with what it left); retiring switches a template off, never deletes it. Runs before obligations are asked for a template code (order 60).
/// </summary>
internal sealed partial class ReturnTemplatePackHandler : IPackObjectHandler
{
    private static readonly string[] Kinds = [ComplianceKinds.Register, ComplianceKinds.Return, ComplianceKinds.Certificate];

    public string ObjectType => ComplianceEvents.PackObjectType;

    public string ModuleId => "hrm";

    public PackObjectScope Scope => PackObjectScope.CompanyOfCountry;

    public int Order => 60;

    public string? Validate(string key, JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!CodeShape().IsMatch(key))
        {
            return "the key is the template's code (letters, digits, '_', '.' and '-', at most 40)";
        }

        var extra = value.Select(p => p.Key).Where(k => k is not ("name" or "kind" or "registerKind" or "authority" or "fileType" or "layout" or "fieldSources")).ToList();
        if (extra.Count > 0)
        {
            return $"unknown fields {string.Join(", ", extra)}";
        }

        if (value["name"] is not JsonObject name || name["en"] is null || name["ur"] is null
            || name.Any(p => p.Key is not ("en" or "ur") || p.Value is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Trim().Length == 0 || s.Length > 200))
        {
            return "name holds texts in en and ur of 1 to 200 characters";
        }

        if (Text(value, "kind") is not { } kind || !Kinds.Contains(kind, StringComparer.Ordinal))
        {
            return "kind is register, return or certificate";
        }

        if (Text(value, "fileType") is not { } fileType || !ComplianceRules.FileTypes.Contains(fileType, StringComparer.Ordinal))
        {
            return "fileType is csv, xlsx or pdf";
        }

        if (value["authority"] is { } authority && (authority is not JsonValue a || !a.TryGetValue<string>(out var text) || text.Length is 0 or > 200))
        {
            return "authority is a text of 1 to 200 characters";
        }

        if (value["layout"] is not JsonObject layout)
        {
            return "layout is an object";
        }

        if (value["fieldSources"] is { } sources && sources is not JsonObject)
        {
            return "fieldSources is an object";
        }

        if (kind == ComplianceKinds.Register)
        {
            if (fileType == "pdf")
            {
                return "a register is csv or xlsx";
            }

            var registerKind = Text(value, "registerKind");
            if (registerKind is null || !ComplianceRules.RegisterKinds.Contains(registerKind, StringComparer.Ordinal))
            {
                return "registerKind is muster_roll or wage_register for a register";
            }

            if (ReturnTemplateService.CheckLayout(registerKind, JsonSerializer.Deserialize<JsonElement>(layout.ToJsonString())) is { } problem)
            {
                return $"layout: {problem}";
            }

            if (value["fieldSources"] is not null)
            {
                return "a register has no fieldSources";
            }
        }
        else
        {
            if (value["registerKind"] is not null)
            {
                return "a return or certificate has no registerKind";
            }

            if (ReturnRules.CheckTemplate(kind, fileType, layout, value["fieldSources"] as JsonObject) is { } problem)
            {
                return problem; // S1.46b: the mechanism's own shape (a document layout code and a data source); no statutory layout is shipped or checked here (AS-4)
            }
        }

        return null;
    }

    public JsonObject Normalize(JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var o = new JsonObject
        {
            ["name"] = new JsonObject(((JsonObject)value["name"]!).Where(p => p.Key is "en" or "ur").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
            ["kind"] = Text(value, "kind"),
            ["fileType"] = Text(value, "fileType"),
            ["layout"] = value["layout"]!.DeepClone(),
        };
        if (Text(value, "registerKind") is { } registerKind)
        {
            o["registerKind"] = registerKind;
        }

        if (Text(value, "authority") is { } authority)
        {
            o["authority"] = authority;
        }

        if (value["fieldSources"] is { } sources)
        {
            o["fieldSources"] = sources.DeepClone();
        }

        return o;
    }

    public async Task<PackObjectState?> ReadAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await using var command = Command(context, """
            select id, name_i18n::text, kind, register_kind, authority, file_type, layout::text, field_sources::text, is_active, source
            from hrm.statutory_return_templates where company_id = $1 and lower(code) = lower($2) for update
            """, context.CompanyId, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var name = JsonNode.Parse(reader.GetString(1)) as JsonObject ?? [];
        var value = new JsonObject
        {
            ["name"] = new JsonObject(name.Where(p => p.Key is "en" or "ur").OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
            ["kind"] = reader.GetString(2),
            ["fileType"] = reader.GetString(5),
            ["layout"] = JsonNode.Parse(reader.GetString(6)),
        };
        if (!reader.IsDBNull(3))
        {
            value["registerKind"] = reader.GetString(3);
        }

        if (!reader.IsDBNull(4))
        {
            value["authority"] = reader.GetString(4);
        }

        if (!reader.IsDBNull(7))
        {
            value["fieldSources"] = JsonNode.Parse(reader.GetString(7));
        }

        if (!reader.GetBoolean(8))
        {
            value["active"] = false;
        }

        if (reader.GetString(9) != "pack")
        {
            value["source"] = reader.GetString(9);
        }

        return new PackObjectState(value, "hrm.statutory_return_templates", reader.GetGuid(0));
    }

    public async Task<IReadOnlyList<PackObjectChange>> WriteAsync(PackObjectContext context, string key, JsonObject value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(value);
        var company = context.CompanyId ?? throw new PackObjectRefusedException(ComplianceErrors.PackRefused, "a template belongs to a company");
        var current = await ReadAsync(context, key, cancellationToken).ConfigureAwait(false);
        var after = Normalize(value);
        after["source"] = "pack";
        try
        {
            if (current is null)
            {
                var id = Guid.CreateVersion7(context.Now);
                await ExecAsync(context, """
                    insert into hrm.statutory_return_templates (id, company_id, code, name_i18n, kind, register_kind, authority, file_type, layout, field_sources, source, version_no, is_active,
                                                                created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, 'pack', 1, true, $11, $12, $11, $12, 1)
                    """, cancellationToken, id, company, key, value["name"], Text(value, "kind"), Text(value, "registerKind"), Text(value, "authority"), Text(value, "fileType"), value["layout"],
                    value["fieldSources"] ?? (object?)null, context.Now, context.ActorUserId).ConfigureAwait(false);
                return [new PackObjectChange("hrm.statutory_return_templates", id, company, "create", null, after)];
            }

            var before = current.Value.DeepClone().AsObject();
            await ExecAsync(context, """
                update hrm.statutory_return_templates set name_i18n = $2, kind = $3, register_kind = $4, authority = $5, file_type = $6, layout = $7, field_sources = $8,
                       source = 'pack', is_active = true, version_no = version_no + 1, updated_at = $9, updated_by = $10, row_version = row_version + 1
                where id = $1
                """, cancellationToken, current.EntityId, value["name"], Text(value, "kind"), Text(value, "registerKind"), Text(value, "authority"), Text(value, "fileType"), value["layout"],
                value["fieldSources"] ?? (object?)null, context.Now, context.ActorUserId).ConfigureAwait(false);
            return [new PackObjectChange("hrm.statutory_return_templates", current.EntityId, company, "update", before, after)];
        }
        catch (PostgresException pg) when (pg.SqlState is "23514" or "23505")
        {
            throw new PackObjectRefusedException(ComplianceErrors.PackRefused, $"template {key}: {pg.MessageText}");
        }
    }

    public async Task<IReadOnlyList<PackObjectChange>> RetireAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var current = await ReadAsync(context, key, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Value["active"] is not null || current.Value["source"] is not null)
        {
            return []; // already off, or the customer's own template
        }

        await ExecAsync(context, "update hrm.statutory_return_templates set is_active = false, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
            cancellationToken, current.EntityId, context.Now, context.ActorUserId).ConfigureAwait(false);
        return [new PackObjectChange("hrm.statutory_return_templates", current.EntityId, context.CompanyId, "update", new JsonObject { ["is_active"] = true }, new JsonObject { ["is_active"] = false })];
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

#pragma warning disable CA2100 // constant SQL text; every value is a parameter
    private static NpgsqlCommand Command(PackObjectContext context, string sql, params object?[] values)
    {
        var text = context.ReadOnly ? sql.Replace(" for update", string.Empty, StringComparison.Ordinal) : sql;
        var command = new NpgsqlCommand(text, (NpgsqlConnection)context.Connection, (NpgsqlTransaction)context.Transaction);
        foreach (var value in values)
        {
            command.Parameters.Add(value is JsonNode node
                ? new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = node.ToJsonString() }
                : value is null ? new NpgsqlParameter { Value = DBNull.Value } : new NpgsqlParameter { Value = value });
        }

        return command;
    }
#pragma warning restore CA2100

    private static async Task ExecAsync(PackObjectContext context, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = Command(context, sql, values);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeShape();
}

/// <summary>
/// HR's rule on "take the pack value" of a pack template (S1.23b review finding 2): the person needs <c>hrm.statutory_return_templates.update</c> in the template's company (data scope, as the template
/// service's own writes); no second person is asked, as the customer's own change of a template is not held either.
/// </summary>
internal sealed class ReturnTemplatePackTakeGuard(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope) : IPackTakeGuard
{
    public string ObjectType => ComplianceEvents.PackObjectType;

    public async Task<PackTakeDecision> DecideAsync(string key, Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company || !await permissions.HasPermissionAsync(CompliancePermissions.TemplatesUpdate, cancellationToken).ConfigureAwait(false))
        {
            return new PackTakeDecision(false, false, "errors.access.forbidden");
        }

        var template = new StatutoryReturnTemplate { CompanyId = company };
        return await scope.AllowsAsync(template, StatutoryReturnTemplateAccess.Scope, "update", new Erp.BuildingBlocks.Infrastructure.Persistence.DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            ? new PackTakeDecision(true, false)
            : new PackTakeDecision(false, false, "errors.access.forbidden");
    }
}
