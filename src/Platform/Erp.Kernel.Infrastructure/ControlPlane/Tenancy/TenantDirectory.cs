using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

/// <summary>
/// Host name → customer, read from the control plane (cp.tenant_domains, FR-KRN-TEN-04) with a short cache. The set of
/// registered host names is held in memory and reloaded every <c>HostCacheSeconds</c>; a host not in it is answered
/// "unknown" without a query and without a cache entry, so made-up host names cost neither control-plane queries nor memory
/// (S1.03 review finding 3). Only registered hosts are cached, so the cache is bounded by cp.tenant_domains. Timing is machine time
/// (<see cref="TimeProvider"/>), not business time: a business clock set back must never keep a stale entry (slice S1.09b,
/// where the entry carries the entitlements the licence state is worked out from).
/// </summary>
public sealed class TenantDirectory(ControlPlaneOptions options, TimeProvider? time = null) : ITenantDirectory, IDisposable
{
    /// <summary>
    /// The runtime code of a database (slice S1.63b, R-751): the customer's code for its production database, <c>code-uat</c> or <c>code-sandbox</c> for a
    /// copy. Customer codes hold only letters and digits (<see cref="Provisioning.TenantCodes"/>), so a copy's code can never be another customer's. Everything
    /// keyed by the bound customer's code (tokens, connection pools, settings cache, field and file keys, file-store prefix, device secrets) is therefore the
    /// copy's own and never production's.
    /// </summary>
    internal const string RuntimeCode = "case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end";

    /// <summary>
    /// The database status requests and background work see (slice S1.63b, R-752): a copy that is not masked yet is still being created, and a sandbox past its
    /// expiry is retired, whatever the row says, so an unmasked or expired copy is never served (fails closed).
    /// </summary>
    private const string ServedStatus = """
        case when d.env_type <> 'production' and d.status <> 'retired' and d.masked_at is null then 'creating'
             when d.env_type <> 'production' and d.expires_at is not null and d.expires_at <= now() then 'retired'
             else d.status end
        """;

    /// <summary>Every database of a customer (callers add the condition that picks one).</summary>
    internal const string SelectAny = "select t.id, " + RuntimeCode + ", t.status, d.id, d.database_name, " + ServedStatus + """
        , c.host, c.port, d.app_secret_ref,
               (select coalesce(jsonb_agg(jsonb_build_object('id', e.id, 'version', e.version, 'status', e.status, 'edition', e.edition,
                        'effective_from', e.effective_from, 'expires_at', e.expires_at, 'claims', e.claims, 'licence_id', e.licence_id, 'signature', encode(e.signature, 'base64'), 'signing_key_id', e.signing_key_id,
                        'revoked', e.licence_id is not null and exists (select 1 from cp.licence_revocations r where r.licence_id = e.licence_id)) order by e.version), '[]'::jsonb)::text
                from cp.entitlements e where e.tenant_id = t.id and e.status <> 'superseded'),
               coalesce((select array_agg(m.module_id order by m.module_id) from cp.tenant_module_versions m where m.tenant_database_id = d.id), '{}'),
               d.env_type, coalesce(d.outbound_allowlist, '[]'::jsonb)::text, d.source_taken_at, d.expires_at, t.code, t.licence_time_seen
        from cp.tenants t
        join cp.tenant_databases d on d.tenant_id = t.id
        join cp.db_clusters c on c.id = d.db_cluster_id
        """;

    /// <summary>The customer's production database (callers add <c>where</c>).</summary>
    internal const string SelectTenant = SelectAny + " and d.env_type = 'production'";

    private readonly ConcurrentDictionary<string, (ResolvedTenant? Tenant, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _hostsGate = new(1, 1);
    private volatile HostSet? _hosts;
    private long _queries;

    private sealed record HostSet(HashSet<string> Hosts, DateTimeOffset Expires);

    /// <summary>Control-plane queries made so far (tests: unknown hosts make none beyond the host-set reload).</summary>
    internal long Queries => Interlocked.Read(ref _queries);

    /// <summary>Cached entries (tests: bounded by the registered host names).</summary>
    internal int CachedEntries => _cache.Count;

    public async ValueTask<ResolvedTenant?> FindByHostAsync(string normalizedHost, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedHost);
        var now = (time ?? TimeProvider.System).GetUtcNow();
        if (_cache.TryGetValue(normalizedHost, out var hit) && hit.Expires > now)
        {
            return hit.Tenant;
        }

        var hosts = await HostsAsync(now, cancellationToken).ConfigureAwait(false);
        if (!hosts.Contains(normalizedHost))
        {
            _cache.TryRemove(normalizedHost, out _); // a host that was removed from the registry
            return null;
        }

        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _queries);
        // A host names the customer and, since S1.63b, which of its databases: no database named is the production one (R-751).
        var tenant = await ReadAsync(connection, SelectAny + """
             join cp.tenant_domains h on h.tenant_id = t.id
            where h.host = $1 and (d.id = h.tenant_database_id or (h.tenant_database_id is null and d.env_type = 'production'))
              and coalesce(h.domain_state, 'active') = 'active' -- S1.74a-r1 (R-1254): a pending or removed custom domain is never served
            """, normalizedHost, cancellationToken).ConfigureAwait(false);
        _cache[normalizedHost] = (tenant, now.AddSeconds(options.HostCacheSeconds));
        return tenant;
    }

    /// <summary>The registered host names, reloaded by one caller at a time once they are older than HostCacheSeconds.</summary>
    private async ValueTask<HashSet<string>> HostsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_hosts is { } current && current.Expires > now)
        {
            return current.Hosts;
        }

        await _hostsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_hosts is { } fresh && fresh.Expires > now)
            {
                return fresh.Hosts;
            }

            var hosts = new HashSet<string>(StringComparer.Ordinal);
            await using (var connection = new NpgsqlConnection(options.ConnectionString))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _queries);
                await using var command = new NpgsqlCommand("select host from cp.tenant_domains where coalesce(domain_state, 'active') = 'active'", connection);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    hosts.Add(reader.GetString(0));
                }
            }

            _hosts = new HostSet(hosts, now.AddSeconds(options.HostCacheSeconds));
            return hosts;
        }
        finally
        {
            _hostsGate.Release();
        }
    }

    /// <summary>
    /// The customer database with this runtime code (control-plane operations: migrator, provisioning, backups, background work): the production database for
    /// a customer code, the UAT or sandbox copy that is not retired for <c>code-uat</c> or <c>code-sandbox</c> (slice S1.63b).
    /// </summary>
    public static Task<ResolvedTenant?> FindByCodeAsync(NpgsqlConnection connection, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var (customer, environment) = EnvironmentCodes.Split(code);
        return environment is null
            ? ReadAsync(connection, SelectTenant + " where t.code = $1", customer, cancellationToken)
            : ReadAsync(connection, SelectAny + " where t.code = $1 and d.env_type = $2 and d.status <> 'retired'", customer, cancellationToken, environment);
    }

    /// <summary>
    /// A customer database by its id, whatever its environment (slice S1.63a: a fleet run migrates each database of its plan). Control-plane
    /// operations only; requests are always resolved by host name.
    /// </summary>
    public static Task<ResolvedTenant?> FindByDatabaseIdAsync(NpgsqlConnection connection, Guid tenantDatabaseId, CancellationToken cancellationToken) =>
        ReadAsync(connection, SelectAny + " where d.id = $1::uuid", tenantDatabaseId.ToString(), cancellationToken);

    /// <summary>
    /// Codes of the customers background work serves now (slice S1.10b escalation): active, with a ready production
    /// database; only <paramref name="onlyCode"/> when given.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ServedCodesAsync(NpgsqlConnection connection, string? onlyCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
#pragma warning disable CA2100 // constant SQL text; the code is a parameter
        await using var command = new NpgsqlCommand(ServedCodesSql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)onlyCode ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        var codes = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            codes.Add(reader.GetString(0));
        }

        return codes;
    }

    /// <summary>Forgets cached lookups (after a lifecycle change made by this process).</summary>
    public void Dispose() => _hostsGate.Dispose();

    public void Invalidate()
    {
        _cache.Clear();
        _hosts = null;
    }

    /// <summary>
    /// The databases background work serves besides production (slice S1.63b): a copy only once it is masked and while it has not expired. Used with the
    /// <c>t</c> and <c>d</c> aliases.
    /// </summary>
    private const string ServedCodesSql = "select x.code from (select " + RuntimeCode + " as code from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id"
        + " where t.status = 'active' and d.status = 'ready' and " + ServedCopy + ") x where ($1::text is null or x.code = $1) order by x.code";

    internal const string ServedCopy = "(d.env_type = 'production' or (d.masked_at is not null and (d.expires_at is null or d.expires_at > now())))";

    internal static async Task<ResolvedTenant?> ReadAsync(NpgsqlConnection connection, string sql, string key, CancellationToken cancellationToken, string? second = null)
    {
#pragma warning disable CA2100 // constant SQL text; the key is a parameter
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter { Value = key });
        if (second is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = second });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ResolvedTenant(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4), reader.GetString(5),
            reader.GetString(6), reader.GetInt32(7), reader.GetString(8), Entitlements(reader.GetString(9)),
            new HashSet<string>(reader.GetFieldValue<string[]>(10), StringComparer.Ordinal))
        {
            EnvType = reader.GetString(11),
            OutboundAllowlist = System.Text.Json.JsonSerializer.Deserialize<List<string>>(reader.GetString(12)) ?? [],
            SourceTakenAt = reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            ExpiresAt = reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            CustomerCode = reader.GetString(15),
            LicenceTimeSeen = reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
        };
    }

    /// <summary>The current and scheduled entitlements of the lookup (slice S1.09b), in version order.</summary>
    private static List<EntitlementRecord> Entitlements(string json)
    {
        var rows = new List<EntitlementRecord>();
        foreach (var row in JsonNode.Parse(json)!.AsArray())
        {
            var expires = row!["expires_at"]?.GetValue<string>();
            rows.Add(new EntitlementRecord(
                Guid.Parse(row["id"]!.GetValue<string>()), row["version"]!.GetValue<int>(), row["status"]!.GetValue<string>(), row["edition"]!.GetValue<string>(),
                DateOnly.ParseExact(row["effective_from"]!.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                expires is null ? null : DateOnly.ParseExact(expires, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                row["claims"]!.ToJsonString())
            {
                LicenceId = row["licence_id"]?.GetValue<string>() is { } licence ? Guid.Parse(licence) : null,
                Revoked = row["revoked"]?.GetValue<bool>() == true,
                Signature = row["signature"]?.GetValue<string>(),
                SigningKeyId = row["signing_key_id"]?.GetValue<string>(),
            });
        }

        return rows;
    }
}
