using System.Data.Common;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>The kernel's answers about users for other modules (slice S1.20b), read from iam.users of the bound customer.</summary>
public sealed class UserDirectory(ITenantConnectionProvider tenant, IClock clock) : IUserDirectory
{
    private const string Linkable = "select exists (select 1 from iam.users where id = $1 and not is_deleted and not is_system)";

    public async Task<bool> IsLinkableAsync(Guid userId, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            return await IdentityDb.ScalarAsync<bool>((NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction, Linkable, cancellationToken, userId).ConfigureAwait(false);
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(connection, null, Linkable, cancellationToken, userId).ConfigureAwait(false);
    }

    public async Task<bool> IsActiveAsync(Guid userId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var (c, tx) = ((NpgsqlConnection)transaction.Connection!, (NpgsqlTransaction)transaction);
        var today = await AccountEnd.TodayAsync(c, tx, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(c, tx, $"select exists (select 1 from iam.users u where u.id = $1 and u.status = 'active' and not u.is_deleted and not u.is_system and {AccountEnd.OpenSql("u", "$2")})",
            cancellationToken, userId, today).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<Guid, string>> DisplayNamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var names = new Dictionary<Guid, string>();
        if (userIds.Count == 0)
        {
            return names;
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("select id, display_name from iam.users where id = any($1) and not is_system", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = userIds.Distinct().ToArray() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            names[reader.GetGuid(0)] = reader.GetString(1);
        }

        return names;
    }
}
