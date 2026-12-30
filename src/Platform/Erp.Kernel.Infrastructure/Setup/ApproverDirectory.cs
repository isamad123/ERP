using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Setup;
using Erp.Kernel.Domain.Workflow;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Workflow;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Setup;

/// <summary>Who could approve (contract <see cref="IApproverDirectory"/>): read only, holders counted as the workflow engine counts them (own and group roles, company or all companies).</summary>
public sealed class ApproverDirectory(ITenantConnectionProvider tenant, WorkflowCatalog catalog, ILicensedFeatures licence, IClock clock) : IApproverDirectory
{
    private const string RoutesSql = """
        select d.document_type, v.definition::text from wf.workflow_definitions d
        join wf.workflow_versions v on v.id = d.active_version_id
        where starts_with(d.document_type, $1)
        order by d.document_type
        """;

    public async Task<IReadOnlyList<string>> RolesNobodyHoldsAsync(string documentTypePrefix, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentTypePrefix);
        var routes = new List<(string Type, string Json)>();
        await using (var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand(RoutesSql, connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = documentTypePrefix });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                routes.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        var held = new Dictionary<string, bool>(StringComparer.Ordinal);
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var types = catalog.All.ToDictionary(t => t.Code, StringComparer.Ordinal);
        foreach (var (type, json) in routes)
        {
            if (!types.TryGetValue(type, out var spec) || !await licence.IsLicensedAsync(spec.EntitlementKey, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            using var document = JsonDocument.Parse(json);
            foreach (var codes in RoleOnlySteps(document.RootElement))
            {
                var anyone = false;
                foreach (var code in codes)
                {
                    if (!held.TryGetValue(code, out var has))
                    {
                        held[code] = has = await PeopleHoldingAsync([code], companyId, cancellationToken).ConfigureAwait(false) > 0;
                    }

                    anyone |= has;
                }

                if (!anyone)
                {
                    missing.UnionWith(codes);
                }
            }
        }

        return [.. missing];
    }

    public async Task<int> PeopleHoldingAsync(IReadOnlyCollection<string> roleCodes, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(roleCodes);
        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var today = await AccountEnd.TodayAsync(connection, null, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand($"""
            select count(*) from iam.users u
            where u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$4")} and (
                exists (select 1 from iam.user_roles ur join iam.roles r on r.id = ur.role_id and r.is_active and not r.is_deleted
                        where ur.user_id = u.id and r.code = any($1) and ur.valid_from <= $3 and (ur.valid_to is null or ur.valid_to > $3)
                          and (ur.company_id is null or ur.company_id = $2))
                or exists (select 1 from iam.user_group_roles gr
                           join iam.roles r on r.id = gr.role_id and r.is_active and not r.is_deleted
                           join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = u.id
                           join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                           where r.code = any($1) and gr.valid_from <= $3 and (gr.valid_to is null or gr.valid_to > $3)
                             and (gr.company_id is null or gr.company_id = $2)))
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = roleCodes.ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = companyId });
        command.Parameters.Add(new NpgsqlParameter { Value = today });
        command.Parameters.Add(new NpgsqlParameter { Value = today });
        return checked((int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!);
    }

    /// <summary>For each step whose approvers (and fallback) are roles only, the role codes that could decide it; a step that also asks a person, a manager or a field of the document is left out.</summary>
    private static IEnumerable<IReadOnlyList<string>> RoleOnlySteps(JsonElement route)
    {
        if (!route.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var step in steps.EnumerateArray())
        {
            var codes = new List<string>();
            var rolesOnly = true;
            foreach (var name in (string[])["approver", "fallback"])
            {
                if (!step.TryGetProperty(name, out var approver) || approver.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (approver.TryGetProperty("kind", out var kind) && kind.GetString() == ApproverKinds.Role
                    && approver.TryGetProperty("role", out var role) && role.GetString() is { Length: > 0 } code)
                {
                    codes.Add(code);
                }
                else
                {
                    rolesOnly = false;
                }
            }

            if (rolesOnly && codes.Count > 0)
            {
                yield return codes;
            }
        }
    }
}
