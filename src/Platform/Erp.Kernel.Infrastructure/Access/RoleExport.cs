using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Packs;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Export of roles as configuration-package objects (FR-ADM-ROL-12; slice S1.74a, R-1263): one <c>role</c> object per role in the pack source file shape
/// (<c>{"type": "role", "key", "source", "verify", "value"}</c>), read with the very code the pack handler uses, so a pack built from these files installs the same
/// roles elsewhere. Needs <c>iam.roles.read</c>. Shipped module roles are left out unless named (every installation has them already).
/// </summary>
public sealed class RoleExportService(ITenantConnectionProvider tenant, ITenantContext context, IClock clock, IPermissionChecker permissions, ResourceCatalog resources) : IRoleExport
{
    public async Task<IReadOnlyList<JsonObject>?> ExportAsync(IReadOnlyList<string>? codes, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync("iam.roles.read", cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var named = codes is { Count: > 0 } ? codes.Select(s => s.Trim().ToLowerInvariant()).ToArray() : null;
        var roles = await ApiClientService.ReadAsync(c, null, """
            select id, code, name_i18n::text, description_i18n::text from iam.roles
            where not is_deleted and (($1::text[] is null and source <> 'module') or lower(code) = any($1)) order by code
            """, r => (Id: r.GetGuid(0), Code: r.GetString(1), Name: r.GetString(2), Description: r.IsDBNull(3) ? null : r.GetString(3)), cancellationToken, (object?)named ?? DBNull.Value).ConfigureAwait(false);
        var list = new List<JsonObject>();
        foreach (var role in roles)
        {
            var (perms, scopes, fields) = await RoleHandler.RulesAsync(c, null, role.Id, cancellationToken).ConfigureAwait(false);
            // R-2681: a rule for a field that is gone is of no use elsewhere. (A pack's own comparison still sees it, so an installed role does not look changed.)
            var kept = new JsonArray([.. fields.OfType<JsonObject>().Where(f => FieldRuleKeys.Exists(resources, (string)f["resource"]!, (string)f["field"]!)).Select(f => f.DeepClone())]);
            var value = new JsonObject { ["name"] = JsonNode.Parse(role.Name), ["permissions"] = perms, ["scopes"] = scopes, ["fields"] = kept };
            if (role.Description is not null && JsonNode.Parse(role.Description) is JsonObject d && d["en"] is not null)
            {
                value["description"] = d;
            }

            list.Add(new JsonObject
            {
                ["type"] = "role",
                ["key"] = role.Code,
                ["source"] = $"Exported from {context.TenantCode} on {clock.UtcNow:yyyy-MM-dd}",
                ["verify"] = "review the permissions before installing",
                ["value"] = value,
            });
        }

        return list;
    }
}
