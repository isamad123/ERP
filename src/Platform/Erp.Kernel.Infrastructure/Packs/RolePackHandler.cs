using System.Text.Json.Nodes;
using Erp.Kernel.Contracts.Packs;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Packs;

/// <summary>
/// <c>role</c> (FR-ADM-ROL-12; slice S1.74a, R-1263): a role in a configuration package. Key: the role code; value
/// <c>{"name": {en, ur}, "description": {en, ur}?, "permissions": [codes], "scopes": {resource: data-scope code}, "fields": [{"resource", "field", "access"}]}</c>,
/// the shape <c>GET /api/iam/roles/export</c> writes. Installing makes a role of source <c>pack</c>; a role of the same code made by the customer or a module is
/// never taken over (refused). A permission or data scope the installation does not have is refused, never dropped silently. Adding permissions to a pack role
/// people already hold is refused: that change goes through the role designer, where segregation-of-duties and maker-checker rules apply (R-1263). Retiring
/// switches the role off only when nobody holds it.
/// </summary>
internal sealed partial class RoleHandler : KernelPackHandler
{
    public const string RoleCodeTaken = "errors.packs.role_code_taken";
    public const string RoleInUse = "errors.packs.role_in_use";
    public const string UnknownPermission = "errors.packs.role_permission_unknown";
    public const string UnknownScope = "errors.packs.role_scope_unknown";
    public const string UnknownField = "errors.packs.role_field_unknown";
    private static readonly string[] Accesses = ["hidden", "masked", "read_only", "editable"];

    public override string ObjectType => "role";

    public override int Order => 60;

    public override string? Validate(string key, JsonObject value)
    {
        if (!CodePattern().IsMatch(key))
        {
            return "the key is a role code (lower-case letters, digits, '_', '.', '-'; at most 40)";
        }

        if ((Fields(value, "name", "description", "permissions", "scopes", "fields") ?? I18n(value["name"], "name")) is { } problem)
        {
            return problem;
        }

        if (value["description"] is not null && I18n(value["description"], "description", 1000) is { } description)
        {
            return description;
        }

        if (value["permissions"] is not JsonArray permissions || permissions.Count > 2000 || permissions.Any(p => p is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length is 0 or > 120))
        {
            return "permissions is a list of permission codes";
        }

        if (value["scopes"] is not null and not JsonObject || (value["scopes"] as JsonObject)?.Any(p => p.Value is not JsonValue v || !v.TryGetValue<string>(out _)) == true)
        {
            return "scopes is an object of resource to data-scope code";
        }

        if (value["fields"] is not null and not JsonArray || (value["fields"] as JsonArray)?.Any(f => f is not JsonObject o || o["resource"] is null || o["field"] is null
                || o["access"]?.GetValue<string>() is not { } access || !Accesses.Contains(access)) == true)
        {
            return "fields is a list of {resource, field, access} with access hidden, masked, read_only or editable";
        }

        return null;
    }

    public override JsonObject Normalize(JsonObject value)
    {
        var normal = new JsonObject
        {
            ["name"] = Texts(value["name"]),
            ["permissions"] = new JsonArray([.. (value["permissions"] as JsonArray ?? []).Select(p => p!.GetValue<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(p => (JsonNode)p)]),
            ["scopes"] = new JsonObject((value["scopes"] as JsonObject ?? []).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone()))),
            ["fields"] = new JsonArray([.. (value["fields"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(f => (Resource: f["resource"]!.GetValue<string>(), Field: f["field"]!.GetValue<string>(), Access: f["access"]!.GetValue<string>()))
                .OrderBy(f => f.Resource, StringComparer.Ordinal).ThenBy(f => f.Field, StringComparer.Ordinal)
                .Select(f => (JsonNode)new JsonObject { ["resource"] = f.Resource, ["field"] = f.Field, ["access"] = f.Access })]),
        };
        if (value["description"] is JsonObject description)
        {
            normal["description"] = Texts(description);
        }

        return normal;
    }

    public override async Task<PackObjectState?> ReadAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        Guid id;
        bool active;
        JsonObject value;
        await using (var command = Command(context, "select id, name_i18n::text, description_i18n::text, is_active from iam.roles where lower(code) = lower($1) and not is_deleted for update", key))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            id = reader.GetGuid(0);
            active = reader.GetBoolean(3);
            value = new JsonObject { ["name"] = Texts(JsonNode.Parse(reader.GetString(1))) };
            if (!reader.IsDBNull(2) && JsonNode.Parse(reader.GetString(2)) is JsonObject d && d["en"] is not null)
            {
                value["description"] = Texts(d);
            }
        }

        var (permissions, scopes, fields) = await RulesAsync(Db(context), Tx(context), id, cancellationToken).ConfigureAwait(false);
        value["permissions"] = permissions;
        value["scopes"] = scopes;
        value["fields"] = fields;
        return new PackObjectState(Active(Normalize(value), active), "iam.roles", id);
    }

    /// <summary>A role's permissions, scopes (by data-scope code) and field rules in the pack's shape (shared with the role export).</summary>
    internal static async Task<(JsonArray Permissions, JsonObject Scopes, JsonArray Fields)> RulesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid roleId, CancellationToken ct)
    {
        var permissions = new JsonArray();
        await using (var command = new NpgsqlCommand("select p.code from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 order by p.code", c, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = roleId });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                permissions.Add(reader.GetString(0));
            }
        }

        var scopes = new JsonObject();
        await using (var command = new NpgsqlCommand("select rds.resource_type, ds.code from iam.role_data_scopes rds join iam.data_scopes ds on ds.id = rds.data_scope_id where rds.role_id = $1 order by rds.resource_type", c, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = roleId });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes[reader.GetString(0)] = reader.GetString(1);
            }
        }

        var fields = new JsonArray();
        await using (var command = new NpgsqlCommand("select resource_type, field_key, access from iam.field_policies where role_id = $1 order by resource_type, field_key", c, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = roleId });
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                fields.Add(new JsonObject { ["resource"] = reader.GetString(0), ["field"] = reader.GetString(1), ["access"] = reader.GetString(2) });
            }
        }

        return (permissions, scopes, fields);
    }

    public override async Task<IReadOnlyList<PackObjectChange>> WriteAsync(PackObjectContext context, string key, JsonObject value, CancellationToken cancellationToken)
    {
        var c = Db(context);
        var tx = Tx(context);
        var wanted = Normalize(value);
        var codes = wanted["permissions"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray();
        var known = await Count(c, tx, "select count(*) from iam.permissions where code = any($1) and retired_at is null", cancellationToken, (object)codes).ConfigureAwait(false);
        if (known != codes.Length)
        {
            throw new PackObjectRefusedException(UnknownPermission, $"role {key}: {codes.Length - known} permission(s) do not exist in this installation");
        }

        var scopeCodes = wanted["scopes"]!.AsObject().Select(p => p.Value!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (await Count(c, tx, "select count(*) from iam.data_scopes where lower(code) = any(select lower(x) from unnest($1::text[]) x)", cancellationToken, (object)scopeCodes).ConfigureAwait(false) != scopeCodes.Length)
        {
            throw new PackObjectRefusedException(UnknownScope, $"role {key}: a data scope does not exist in this installation");
        }

        // Review S1.74a1 L4: a field rule names a resource this installation has (it has permissions) and a field key, a class (class:personal|restricted|salary) or custom.
        var ruleResources = wanted["fields"]!.AsArray().OfType<JsonObject>().Select(f => f["resource"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToArray();
        if (await Count(c, tx, "select count(distinct r) from unnest($1::text[]) r where exists (select 1 from iam.permissions p where p.code like r || '.%')", cancellationToken,
                (object)ruleResources).ConfigureAwait(false) != ruleResources.Length
            || wanted["fields"]!.AsArray().OfType<JsonObject>().Any(f => !FieldKeyPattern().IsMatch(f["field"]!.GetValue<string>())))
        {
            throw new PackObjectRefusedException(UnknownField, $"role {key}: a field rule names a resource or field this installation does not have");
        }

        var current = await ReadAsync(context, key, cancellationToken).ConfigureAwait(false);
        Guid id;
        string action;
        if (current is null)
        {
            id = Guid.CreateVersion7(context.Now);
            action = "create";
            await ExecAsync(context, """
                insert into iam.roles (id, code, name_i18n, description_i18n, source, is_active, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, 'pack', true, $5, $6, $5, $6)
                """, cancellationToken, id, key, wanted["name"]!.DeepClone(), (object?)wanted["description"]?.DeepClone() ?? DBNull.Value, context.Now, context.ActorUserId).ConfigureAwait(false);
        }
        else
        {
            id = current.EntityId;
            action = "update";
            if (await Text(c, tx, "select source from iam.roles where id = $1", cancellationToken, id).ConfigureAwait(false) != "pack")
            {
                throw new PackObjectRefusedException(RoleCodeTaken, $"role {key} exists and was not installed by a pack");
            }

            // A pack never widens what people already hold (review S1.74a1 M3): more permissions, any change of a data scope, or a field rule that opens a field are
            // refused while anyone holds the role; the role designer does that, through the segregation-of-duties gate and the held changes of sensitive roles.
            if (Widens(current.Value, wanted) && await HeldAsync(c, tx, id, context.Today, cancellationToken).ConfigureAwait(false))
            {
                throw new PackObjectRefusedException(RoleInUse, $"role {key} is held by people; widen it in the role designer");
            }

            await ExecAsync(context, """
                update iam.roles set name_i18n = $2, description_i18n = $3, is_active = true, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                """, cancellationToken, id, wanted["name"]!.DeepClone(), (object?)wanted["description"]?.DeepClone() ?? DBNull.Value, context.Now, context.ActorUserId).ConfigureAwait(false);
            await ExecAsync(context, "delete from iam.role_permissions where role_id = $1", cancellationToken, id).ConfigureAwait(false);
            await ExecAsync(context, "delete from iam.role_data_scopes where role_id = $1", cancellationToken, id).ConfigureAwait(false);
            await ExecAsync(context, "delete from iam.field_policies where role_id = $1", cancellationToken, id).ConfigureAwait(false);
        }

        await ExecAsync(context, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2) and retired_at is null",
            cancellationToken, id, codes).ConfigureAwait(false);
        foreach (var (resource, scope) in wanted["scopes"]!.AsObject())
        {
            await ExecAsync(context, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, $2, s.id from iam.data_scopes s where lower(s.code) = lower($3)",
                cancellationToken, id, resource, scope!.GetValue<string>()).ConfigureAwait(false);
        }

        foreach (var f in wanted["fields"]!.AsArray().OfType<JsonObject>())
        {
            await ExecAsync(context, """
                insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                """, cancellationToken, Guid.CreateVersion7(context.Now), id, f["resource"]!.GetValue<string>(), f["field"]!.GetValue<string>(), f["access"]!.GetValue<string>(),
                context.Now, context.ActorUserId).ConfigureAwait(false);
        }

        // The role's own security event, as the role designer raises it, so permission-change alerts and reports see a pack's change too (FR-ADM-SEC-03, FR-ADM-ROL-11).
        await Access.AccessDb.RaiseAsync(c, tx, current is null ? Erp.Kernel.Contracts.Access.AccessEvents.RoleCreated : Erp.Kernel.Contracts.Access.AccessEvents.RolePermissionsChanged,
            "iam.role", id, context.ActorUserId, context.Now, new { code = key, source = "pack", permissions = codes }, cancellationToken).ConfigureAwait(false);
        return [new PackObjectChange("iam.roles", id, null, action, current?.Value, wanted)];
    }

    public override async Task<IReadOnlyList<PackObjectChange>> RetireAsync(PackObjectContext context, string key, CancellationToken cancellationToken)
    {
        var current = await ReadAsync(context, key, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Value["active"] is not null
            || await Text(Db(context), Tx(context), "select source from iam.roles where id = $1", cancellationToken, current.EntityId).ConfigureAwait(false) != "pack"
            || await HeldAsync(Db(context), Tx(context), current.EntityId, context.Today, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        await ExecAsync(context, "update iam.roles set is_active = false, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
            cancellationToken, current.EntityId, context.Now, context.ActorUserId).ConfigureAwait(false);
        return [new PackObjectChange("iam.roles", current.EntityId, null, "update", new JsonObject { ["is_active"] = true }, new JsonObject { ["is_active"] = false })];
    }

    /// <summary>
    /// True when the pack's role gives more than the installed one: a permission it lacks, a data scope added or changed (scopes have no order the pack can compare),
    /// a field rule removed (the field falls back to its class) or made more open, or a new field rule that is not <c>hidden</c>.
    /// </summary>
    internal static bool Widens(JsonObject installed, JsonObject wanted)
    {
        var had = (installed["permissions"] as JsonArray ?? []).Select(p => p!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if ((wanted["permissions"] as JsonArray ?? []).Any(p => !had.Contains(p!.GetValue<string>())))
        {
            return true;
        }

        var scopesBefore = (installed["scopes"] as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.GetValue<string>()?.ToLowerInvariant(), StringComparer.Ordinal);
        var scopesAfter = (wanted["scopes"] as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.GetValue<string>()?.ToLowerInvariant(), StringComparer.Ordinal);
        if (scopesBefore.Count != scopesAfter.Count || scopesAfter.Any(p => !scopesBefore.TryGetValue(p.Key, out var before) || before != p.Value))
        {
            return true;
        }

        static Dictionary<(string, string), int> Rules(JsonObject role) => (role["fields"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(f => (f["resource"]!.GetValue<string>(), f["field"]!.GetValue<string>()), f => Array.IndexOf(AccessOrder, f["access"]!.GetValue<string>()));
        var rulesBefore = Rules(installed);
        var rulesAfter = Rules(wanted);
        return rulesBefore.Any(r => !rulesAfter.ContainsKey(r.Key) && r.Value < AccessOrder.Length - 1)
            || rulesAfter.Any(r => rulesBefore.TryGetValue(r.Key, out var before) ? r.Value > before : r.Value > 0);
    }

    /// <summary>Field access words from the most closed to the most open (iam.field_policies.access).</summary>
    private static readonly string[] AccessOrder = ["hidden", "masked", "read_only", "editable"];

    private static async Task<bool> HeldAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, DateOnly today, CancellationToken ct) =>
        await Count(c, tx, """
            select (select count(*) from iam.user_roles where role_id = $1 and (valid_to is null or valid_to > $2))
                 + (select count(*) from iam.user_group_roles where role_id = $1 and (valid_to is null or valid_to > $2))
            """, ct, roleId, today).ConfigureAwait(false) > 0;

    private static async Task<long> Count(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);
        foreach (var v in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = v });
        }

        return (long)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    private static async Task<string?> Text(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, c, tx);
        foreach (var v in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = v });
        }

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(class:(personal|restricted|salary)|custom(\.[a-z][a-z0-9_]{0,62})?|[a-z][a-z0-9_]{0,62})$")]
    private static partial System.Text.RegularExpressions.Regex FieldKeyPattern();
}
