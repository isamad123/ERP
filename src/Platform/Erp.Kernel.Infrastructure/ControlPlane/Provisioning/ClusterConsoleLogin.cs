using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

/// <summary>
/// The login with which the API host does the console's customer actions on a database server (slice X2, R-3340): creating a customer, a UAT or sandbox copy, a fleet rollback. It is no
/// superuser; it may create databases and roles and works with the roles it made or was given: the customers' own logins of this server. The operator makes it with the administrator's
/// login (<c>cluster add</c>, <c>migrate</c>, <c>cluster credentials</c>), and gives it every customer login an operator command makes.
/// </summary>
public static class ClusterConsoleLogin
{
    /// <summary>One name per registered server; a server name that is no plain role name keeps its readable part and a short digest.</summary>
    public static string NameOf(string clusterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clusterName);
        var plain = new string([.. clusterName.Select(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' ? c : '_')]);
        return plain == clusterName && plain.Length <= 40 ? "erp_console_" + plain
            : $"erp_console_{(plain.Length > 32 ? plain[..32] : plain)}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clusterName)))[..8]}";
    }

    /// <summary>Makes the login or repairs it (rights, password, memberships). <paramref name="admin"/> is a connection of the server's administrator. Safe to repeat.</summary>
    public static async Task EnsureAsync(NpgsqlConnection admin, ISecretStore secrets, string clusterName, IReadOnlyCollection<string> customerLogins, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(admin);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(customerLogins);
        var login = NameOf(clusterName);
        var reference = ClusterSecretRefs.Console(clusterName);
        var credential = await secrets.GetAsync(reference, cancellationToken).ConfigureAwait(false) is { } stored ? DatabaseCredential.Parse(stored) : null;
        if (credential is null || credential.Username != login)
        {
            credential = new DatabaseCredential(login, DatabaseCredential.NewPassword());
            await secrets.PutAsync(reference, credential.ToSecret(), cancellationToken).ConfigureAwait(false);
        }

        // Roles and their rights belong to the whole server: two operator commands at the same moment go one after the other (released with the connection).
        await Sql.ExecuteAsync(admin, null, "select pg_advisory_lock(hashtext('erp.cluster_console_login'))", cancellationToken).ConfigureAwait(false);
        await ClusterAdministrator.EnsureGroupRolesAsync(admin, cancellationToken).ConfigureAwait(false);
        var name = Sql.Identifier(login);
        var exists = await ExistsAsync(admin, login, cancellationToken).ConfigureAwait(false);
        var statement = await Sql.ScalarAsync<string>(admin, null,
            $"select format('{(exists ? "alter" : "create")} role %I with login inherit nosuperuser createdb createrole noreplication nobypassrls password %L', $1, $2)",
            cancellationToken, login, ClusterAdministrator.ScramVerifier(credential.Password, RandomNumberGenerator.GetBytes(16))).ConfigureAwait(false);
        await Sql.ExecuteAsync(admin, null, statement!, cancellationToken).ConfigureAwait(false);
        // A role it creates is its own to use at once (PostgreSQL 16: otherwise only to administer).
        await Sql.ExecuteAsync(admin, null, $"alter role {name} set createrole_self_grant = 'set, inherit'", cancellationToken).ConfigureAwait(false);
        // Masking a copy holds the copy's triggers off for its transaction: the console gives that right to the copy's own login for the time of the masking (MayHoldTriggersAsync).
        await Sql.ExecuteAsync(admin, null, $"grant set on parameter session_replication_role to {name} with grant option", cancellationToken).ConfigureAwait(false);
        foreach (var role in TenantLogins.GroupRoles)
        {
            // It may put a customer's login into its group; it is no member itself.
            await Sql.ExecuteAsync(admin, null, $"grant {Sql.Identifier(role)} to {name} with admin true, inherit false, set false", cancellationToken).ConfigureAwait(false);
        }

        await GiveAsync(admin, login, customerLogins, cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(admin, null, "select pg_advisory_unlock(hashtext('erp.cluster_console_login'))", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives the console's login the customer logins somebody else just made; nothing when the server has no such login, or when it made them itself.</summary>
    public static async Task GiveNewAsync(NpgsqlConnection connection, string clusterName, IReadOnlyCollection<string> customerLogins, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var login = NameOf(clusterName);
        if (await Sql.ScalarAsync<string>(connection, null, "select current_user::text", cancellationToken).ConfigureAwait(false) != login
            && await ExistsAsync(connection, login, cancellationToken).ConfigureAwait(false))
        {
            await GiveAsync(connection, login, customerLogins, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task GiveAsync(NpgsqlConnection connection, string login, IReadOnlyCollection<string> customerLogins, CancellationToken cancellationToken)
    {
        var there = new List<string>();
        await using (var command = Sql.Command(connection, null, "select rolname::text from pg_roles where rolname = any($1) order by 1", [customerLogins.ToArray()]))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                there.Add(reader.GetString(0));
            }
        }

        foreach (var customer in there)
        {
            await Sql.ExecuteAsync(connection, null, $"grant {Sql.Identifier(customer)} to {Sql.Identifier(login)} with admin true, inherit true, set true", cancellationToken).ConfigureAwait(false);
        }
    }

    private static Task<bool> ExistsAsync(NpgsqlConnection connection, string role, CancellationToken cancellationToken) =>
        Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_roles where rolname = $1)", cancellationToken, role);
}
