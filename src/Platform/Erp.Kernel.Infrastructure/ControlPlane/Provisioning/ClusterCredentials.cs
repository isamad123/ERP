using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

/// <summary>
/// What was done for one database server. <paramref name="Missing"/>: no store holds its administrator's credential; <paramref name="Refused"/>: the server cannot be reached or does not take
/// it. In both cases <c>cluster add</c> gives it again.
/// </summary>
public sealed record ClusterCredentialOutcome(string Cluster, bool Missing, bool Refused, bool Taken, bool StillWithHosts);

/// <summary>
/// The operator's work on the credentials of the registered database servers (slice X2, R-3340): each administrator credential stands in the operator's store, each server has the
/// console's login with every login a customer has on that server (also of one who moved away and left a database there, or of a server registered under a second name), and the store of the hosts keeps no administrator credential.
/// </summary>
public sealed class ClusterCredentials(ControlPlaneOptions options, EncryptedFileSecretStore hosts, EncryptedFileSecretStore operators)
{
    /// <summary>
    /// One server, or every server that is not retired. <paramref name="takeFromHosts"/> is false while hosts of an older release are still in service beside the new one
    /// (<c>migrate --control-plane-only yes</c>): the credential is copied, and taken out of the hosts' store by <c>cluster credentials</c> once they are gone.
    /// </summary>
    public async Task<IReadOnlyList<ClusterCredentialOutcome>> ArrangeAsync(bool takeFromHosts, string? clusterName, CancellationToken cancellationToken)
    {
        var outcomes = new List<ClusterCredentialOutcome>();
        var secrets = new OperatorSecretStore(hosts, operators);
        foreach (var (cluster, logins) in await ClustersAsync(clusterName, cancellationToken).ConfigureAwait(false))
        {
            var before = await hosts.GetAsync(cluster.AdminSecretRef, cancellationToken).ConfigureAwait(false);
            var kept = await operators.GetAsync(cluster.AdminSecretRef, cancellationToken).ConfigureAwait(false);
            if (kept is null && before is null)
            {
                outcomes.Add(new ClusterCredentialOutcome(cluster.Name, Missing: true, Refused: false, Taken: false, StillWithHosts: false));
                continue;
            }

            // The operator's credential first, then the one of the hosts (a password changed with an older release stands only there): what the server takes is kept (R-3778).
            NpgsqlConnection? admin = null;
            var accepted = string.Empty;
            foreach (var candidate in new[] { kept, before }.OfType<string>().Distinct(StringComparer.Ordinal))
            {
                try
                {
                    admin = await ClusterAdministrator.OpenServerAsync(cluster, DatabaseCredential.Parse(candidate), cancellationToken).ConfigureAwait(false);
                    accepted = candidate;
                    break;
                }
                catch (NpgsqlException)
                {
                    // Said in the outcome; the other servers and the customers are not held up by it.
                }
            }

            if (admin is null)
            {
                // Nothing is taken out while the server takes none of them.
                if (kept is null)
                {
                    await operators.PutAsync(cluster.AdminSecretRef, before!, cancellationToken).ConfigureAwait(false);
                }

                outcomes.Add(new ClusterCredentialOutcome(cluster.Name, Missing: false, Refused: true, Taken: false, StillWithHosts: before is not null));
                continue;
            }

            await using (admin.ConfigureAwait(false))
            {
                await ClusterConsoleLogin.EnsureAsync(admin, secrets, cluster.Name, logins, cancellationToken).ConfigureAwait(false);
            }

            await operators.PutAsync(cluster.AdminSecretRef, accepted, cancellationToken).ConfigureAwait(false);
            var taken = takeFromHosts && await hosts.RemoveAsync(cluster.AdminSecretRef, cancellationToken).ConfigureAwait(false);
            outcomes.Add(new ClusterCredentialOutcome(cluster.Name, Missing: false, Refused: false, taken, StillWithHosts: before is not null && !takeFromHosts));
        }

        return outcomes;
    }

    private async Task<List<(ClusterInfo Cluster, List<string> Logins)>> ClustersAsync(string? name, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var customers = await Sql.ScalarAsync<string[]>(connection, null, "select coalesce(array_agg(code order by code), '{}') from cp.tenants where status <> 'deleted'", cancellationToken).ConfigureAwait(false);
        var logins = customers!.SelectMany(code => TenantLogins.All.SelectMany(l => new[] { TenantLogins.LoginName(code, l.Kind) }
            .Concat(EnvironmentTypes.Copies.Select(env => TenantLogins.EnvironmentLoginName(code, env, l.Kind))))).ToList();
        var clusters = new List<(ClusterInfo Cluster, List<string> Logins)>();
        await using var command = Sql.Command(connection, null, """
            select c.id, c.name, c.host, c.port, c.admin_secret_ref, c.status, c.max_databases from cp.db_clusters c
            where c.status <> 'retired' and ($1::text is null or c.name = $1) order by c.name
            """, [name]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            clusters.Add((new ClusterInfo(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetInt32(6)), logins));
        }

        return clusters;
    }
}
