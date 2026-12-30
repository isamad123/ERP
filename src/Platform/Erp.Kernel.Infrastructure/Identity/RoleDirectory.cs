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
