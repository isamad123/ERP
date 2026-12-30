using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Contracts.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>The kernel's answers about roles for other modules (slice S1.25a), read from iam.roles and iam.user_roles of the bound customer.</summary>
public sealed class RoleDirectory(ITenantConnectionProvider tenant) : IRoleDirectory
{
    private const string CodeSql = "select code from iam.roles where id = $1 and is_active and not is_deleted";

    private static readonly string HoldersSql = $"""
        select distinct ur.user_id from iam.user_roles ur
        join iam.roles r on r.id = ur.role_id
        join iam.users u on u.id = ur.user_id
        where ur.role_id = $1 and r.is_active and not r.is_deleted and u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$4")}
          and ur.valid_from <= $3 and (ur.valid_to is null or ur.valid_to > $3) and (ur.company_id is null or ur.company_id = $2)
        order by ur.user_id
        """;

    private static readonly string PermissionHoldersSql = $"""
        select distinct a.user_id from (
            select ur.user_id, ur.role_id, ur.company_id, ur.valid_from, ur.valid_to from iam.user_roles ur
            union all
            select m.user_id, gr.role_id, gr.company_id, gr.valid_from, gr.valid_to from iam.user_group_roles gr
            join iam.user_groups g on g.id = gr.group_id and g.is_active and not g.is_deleted
            join iam.user_group_members m on m.group_id = gr.group_id
        ) a
        join iam.roles r on r.id = a.role_id and r.is_active and not r.is_deleted
        join iam.role_permissions rp on rp.role_id = r.id
        join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = any($1)
        join iam.users u on u.id = a.user_id
        where u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$4")}
          and a.valid_from <= $3 and (a.valid_to is null or a.valid_to > $3) and (a.company_id is null or a.company_id = $2)
        order by a.user_id
        """;

    private static readonly string AnybodyElseSql = $"""
        select u.id from iam.users u
        where u.id <> $3 and u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$5")} and exists (
            select 1 from (
                select ur.role_id from iam.user_roles ur
                where ur.user_id = u.id and ur.valid_from <= $4 and (ur.valid_to is null or ur.valid_to > $4) and (ur.company_id is null or ur.company_id = $2)
                union all
                select gr.role_id from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = u.id
                where gr.valid_from <= $4 and (gr.valid_to is null or gr.valid_to > $4) and (gr.company_id is null or gr.company_id = $2)
            ) h join iam.roles r on r.id = h.role_id and r.is_active and not r.is_deleted
            join iam.role_permissions rp on rp.role_id = r.id
            join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = $1
            join lateral (
                select s.kind, s.definition from iam.role_data_scopes rs join iam.data_scopes s on s.id = rs.data_scope_id and s.is_active
                where rs.role_id = r.id and rs.resource_type in ($6, '*') order by rs.resource_type = '*' limit 1
            ) reach on not jsonb_path_exists(reach.definition, '$.conditions[*]')
                and (reach.kind = 'all' or (reach.kind = 'companies' and reach.definition -> 'company_ids' ? $2::text)))
        limit 1
        """;

    private const string RolesSql = """
        select distinct ur.role_id, ur.company_id from iam.user_roles ur join iam.roles r on r.id = ur.role_id
        where ur.user_id = $1 and r.is_active and not r.is_deleted
          and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $2)
        order by ur.role_id, ur.company_id
        """;

    public async Task<string?> CodeOfActiveAsync(Guid roleId, DbTransaction? transaction, CancellationToken cancellationToken) =>
        (await ReadAsync(CodeSql, r => r.GetString(0), transaction, cancellationToken, roleId).ConfigureAwait(false)).FirstOrDefault();

    public async Task<IReadOnlyList<Guid>> HoldersAsync(Guid roleId, Guid companyId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken) =>
        await ReadAsync(HoldersSql, r => r.GetGuid(0), transaction, cancellationToken, roleId, companyId, at, await TodayAsync(at, transaction, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);

    public async Task<IReadOnlyList<Guid>> HoldersOfPermissionsAsync(IReadOnlyCollection<string> permissions, Guid companyId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        return await ReadAsync(PermissionHoldersSql, r => r.GetGuid(0), null, cancellationToken, permissions.Distinct(StringComparer.Ordinal).ToArray(), companyId, at,
            await TodayAsync(at, null, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
    }

    public async Task<bool> AnybodyElseHoldsAsync(string permission, string resource, Guid companyId, Guid exceptUserId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken) =>
        (await ReadAsync(AnybodyElseSql, r => r.GetGuid(0), transaction, cancellationToken, permission, companyId, exceptUserId, DateOnly.FromDateTime(at.UtcDateTime),
            await TodayAsync(at, transaction, cancellationToken).ConfigureAwait(false), resource).ConfigureAwait(false)).Count > 0;

    private async Task<DateOnly> TodayAsync(DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            return await AccountEnd.TodayAsync((NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction, at, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AccountEnd.TodayAsync(connection, null, at, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RoleAssignment>> AssignmentsOfAsync(Guid userId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken) =>
        await ReadAsync(RolesSql, r => new RoleAssignment(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1)), transaction, cancellationToken, userId, at).ConfigureAwait(false);

    public async Task<IReadOnlyList<RoleInfo>> FindAsync(IReadOnlyCollection<string> codes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(codes);
        return codes.Count == 0 ? [] : await ReadAsync("select code, baseline_code, name_i18n::text from iam.roles where code = any($1) and is_active and not is_deleted order by code",
            r => new RoleInfo(r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(2)) ?? []), null, cancellationToken,
            [codes.Distinct(StringComparer.Ordinal).ToArray()]).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RoleChoice>> ActiveAsync(CancellationToken cancellationToken) =>
        await ReadAsync("select id, code, name_i18n::text from iam.roles where is_active and not is_deleted order by code",
            r => new RoleChoice(r.GetGuid(0), r.GetString(1), JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(2)) ?? []), null, cancellationToken).ConfigureAwait(false);

    private async Task<List<T>> ReadAsync<T>(string sql, Func<NpgsqlDataReader, T> read, DbTransaction? transaction, CancellationToken cancellationToken, params object?[] values)
    {
        NpgsqlConnection? owned = null;
        try
        {
            var connection = transaction is not null ? (NpgsqlConnection)transaction.Connection! : owned = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = IdentityDb.Command(connection, (NpgsqlTransaction?)transaction, sql, values);
            var list = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(read(reader));
            }

            return list;
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
