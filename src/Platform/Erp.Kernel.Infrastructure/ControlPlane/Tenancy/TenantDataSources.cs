using System.Collections.Concurrent;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>
/// One pooled data source per customer database and login (FR-KRN-TEN-03). The credential comes from the secret store;
/// every connection gets the configured statement timeout. A data source can only reach the one database named in
/// its connection string, and its login can connect to no other customer's database (CR-004). Each pool has a small companion pool of the same
/// database and login for the settings cache's reloads (S1.52b, R-523, review S1.52 finding 1): a reload never waits for a connection of the pool that
/// the reads waiting for it hold.
/// </summary>
public sealed class TenantDataSources(ControlPlaneOptions options, ISecretStore secrets) : ITenantDataSourceFactory, ISettingsReloadSource, IAsyncDisposable
{
    /// <summary>Connections of a companion pool: one reload at a time per customer and host, plus first reads of a user's values (S1.52b, CR-130 d).</summary>
    public const int ReloadPoolSize = 3;

    private readonly ConcurrentDictionary<string, (string Address, NpgsqlDataSource Source)> _sources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<System.Data.Common.DbDataSource, NpgsqlDataSource> _companions = new(ReferenceEqualityComparer.Instance);
    private readonly List<NpgsqlDataSource> _retired = [];

    public async ValueTask<NpgsqlDataSource> GetAsync(ResolvedTenant tenant, string loginKind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var secret = await secrets.GetAsync(TenantLogins.SecretRef(tenant.AppSecretRef, loginKind), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No {loginKind} credential is stored for customer {tenant.Code}.");
        var key = tenant.Code + "/" + loginKind;
        // A pool is reused only for the same server, database and credential (S1.03 review finding 6).
        var address = string.Join('\n', tenant.ClusterHost, tenant.ClusterPort.ToString(System.Globalization.CultureInfo.InvariantCulture), tenant.DatabaseName, secret);
        if (_sources.TryGetValue(key, out var existing) && existing.Address == address)
        {
            return existing.Source;
        }

        var credential = DatabaseCredential.Parse(secret);
        var source = Build(tenant, credential, loginKind, options);
        // No connection is opened until the first reload (Npgsql pools are lazy).
        _companions[source] = Build(tenant, credential, loginKind, new ControlPlaneOptions
        {
            ConnectionString = options.ConnectionString, StatementTimeoutSeconds = options.StatementTimeoutSeconds, HostCacheSeconds = options.HostCacheSeconds,
            MaxPoolSizePerTenant = ReloadPoolSize,
        }, "settings");
        lock (_retired)
        {
            if (_sources.TryGetValue(key, out existing))
            {
                _retired.Add(existing.Source); // rotated credential or moved database: keep the old pool alive for requests in flight
            }

            _sources[key] = (address, source);
        }

        return source;
    }

    async ValueTask<System.Data.Common.DbDataSource> ITenantDataSourceFactory.GetAsync(ResolvedTenant tenant, CancellationToken cancellationToken) =>
        await GetAsync(tenant, TenantLogins.ReadWrite, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public System.Data.Common.DbDataSource ReloadSourceOf(System.Data.Common.DbDataSource dataSource) =>
        _companions.TryGetValue(dataSource, out var companion) ? companion : dataSource;

    public static NpgsqlDataSource Build(ResolvedTenant tenant, DatabaseCredential credential, string loginKind, ControlPlaneOptions options, string? purpose = null)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(credential);
        ArgumentNullException.ThrowIfNull(options);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = tenant.ClusterHost,
            Port = tenant.ClusterPort,
            Database = tenant.DatabaseName,
            Username = credential.Username,
            Password = credential.Password,
            Pooling = true,
            MaxPoolSize = options.MaxPoolSizePerTenant,
            ApplicationName = "erp-" + loginKind + (purpose is null ? string.Empty : "-" + purpose),
            ConnectionIdleLifetime = purpose is null ? 300 : 30, // a companion's connections are closed soon after the reload (review S1.52b finding 6)
            ConnectionPruningInterval = purpose is null ? 10 : 5,
            Options = $"-c statement_timeout={options.StatementTimeoutSeconds * 1000}",
        };
        return NpgsqlDataSource.Create(builder.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, source) in _sources.Values)
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var source in _retired)
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var companion in _companions.Values)
        {
            await companion.DisposeAsync().ConfigureAwait(false);
        }
    }
}
