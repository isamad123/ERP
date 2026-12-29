using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>Why a deletion stops, with where to look (names of servers, databases or backup files; never a customer value).</summary>
internal sealed class DeletionStoppedException(string code, params IReadOnlyList<string> places) : Exception(code)
{
    public string Code { get; } = code;

    public IReadOnlyList<string> Places { get; } = places;
}

/// <summary>What there is of a customer at this moment. <paramref name="Counts"/> by kind; the certificate says these numbers.</summary>
internal sealed record Remains(IReadOnlyList<(ClusterInfo Cluster, string Database)> Databases, IReadOnlyList<(ClusterInfo Cluster, string Login)> Logins, IReadOnlyList<string> Backups, IReadOnlyList<string> SkippedServers,
    IReadOnlyDictionary<string, long> Counts);

/// <summary>
/// Destroys everything that belongs to one customer and nothing else (slice G19, R-3376; FR-KRN-TEN-10). A customer's code holds only small letters and digits (<see cref="TenantCodes"/>), so its databases
/// (<c>erp_t_acme</c>, <c>erp_rb_acme_…</c>, <c>erp_e_acme_uat</c>, and any database of its own owner login), its folders (<c>tenants/acme/</c>) and its backups (the customer named inside the encrypted file) can never be a
/// neighbour's whose code begins alike. Every step looks for what is there now and removes it, so an interrupted step is simply done again.
/// </summary>
internal sealed class TenantDestroyer(ControlPlaneOptions console, ISecretStore secrets, IClock clock, IFileStore files, EnvironmentService copies, string backupFolder, byte[] backupKey, FileExchangeOptions exchange, string code)
{
    private readonly ClusterAdministrator _servers = new(secrets);

    /// <summary>The customer's own code and the codes its copies run under.</summary>
    private readonly string[] _runtimeCodes = [code, .. EnvironmentTypes.Copies.Select(e => EnvironmentCodes.Of(code, e))];

    private string[] Owners => [TenantLogins.LoginName(code, TenantLogins.Owner), .. EnvironmentTypes.Copies.Select(e => TenantLogins.EnvironmentLoginName(code, e, TenantLogins.Owner))];

    private string[] LoginNames => [.. TenantLogins.All.SelectMany(l => new[] { TenantLogins.LoginName(code, l.Kind) }.Concat(EnvironmentTypes.Copies.Select(e => TenantLogins.EnvironmentLoginName(code, e, l.Kind))))];

    private IEnumerable<string> SecretFolders => _runtimeCodes.SelectMany(c => new[] { $"tenant/{c}/", $"tenants/{c}/", $"hrm.device.{c}." });

    private IEnumerable<string> ExchangeFolders => exchange.Root is { } root ? _runtimeCodes.Select(c => Path.Combine(root, c)) : [];

    /// <summary>Looks everywhere and touches nothing. Whatever cannot be looked at stops the deletion here, while the customer is still whole.</summary>
    public async Task<Remains> LookAsync(Guid tenantId, CancellationToken ct)
    {
        var (databases, logins, skipped, addresses) = await ServersAsync(tenantId, ct).ConfigureAwait(false);
        var backups = await BackupsAsync(ct).ConfigureAwait(false);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [OffboardingFound.Databases] = databases.Count, [OffboardingFound.Logins] = logins.Count, [OffboardingFound.Addresses] = addresses, [OffboardingFound.Files] = await FilesAsync(ct).ConfigureAwait(false), [OffboardingFound.ExchangeFiles] = ExchangeFiles(),
            [OffboardingFound.Backups] = backups.Count, [OffboardingFound.Secrets] = await SecretsAsync(ct).ConfigureAwait(false),
        };
        return new Remains(databases, logins, backups, skipped, counts);
    }

    private long ExchangeFiles()
    {
        if (exchange.Root is { } root && !Directory.Exists(root))
        {
            throw new DeletionStoppedException(OffboardingStops.ExchangeUnknown, "FileExchange:Root"); // a share that is not mounted is not an empty folder
        }

        return ExchangeFolders.Where(Directory.Exists).Sum(f => new DirectoryInfo(f).LinkTarget is null ? Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories).LongCount() : 1);
    }

    private async Task<(List<(ClusterInfo Cluster, string Database)> Databases, List<(ClusterInfo Cluster, string Login)> Logins, List<string> Skipped, long Addresses)> ServersAsync(Guid tenantId, CancellationToken ct)
    {
        TenantCodes.Validate(code);
        var (clusters, addresses) = await RegistryAsync(tenantId, ct).ConfigureAwait(false);
        var databases = new List<(ClusterInfo, string)>();
        var logins = new List<(ClusterInfo, string)>();
        var skipped = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cluster, needed) in clusters)
        {
            NpgsqlConnection server;
            try
            {
                server = await _servers.OpenAdminAsync(cluster, "postgres", ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                if (needed)
                {
                    throw new DeletionStoppedException(OffboardingStops.ServerUnreachable, cluster.Name);
                }

                skipped.Add(cluster.Name); // retired and switched off: the certificate says that it was not looked at
                continue;
            }

            await using (server.ConfigureAwait(false))
            {
                // One server registered under two names is looked at once: the moment it started, to the microsecond, tells one running server from another (a clone of it started at another moment).
                if (!seen.Add((await Sql.ScalarAsync<string>(server, null, "select pg_postmaster_start_time()::text || ' ' || current_setting('port')", ct).ConfigureAwait(false))!))
                {
                    continue;
                }

                var found = await PlatformDb.ReadAsync(server, null, """
                    select datname, pg_get_userbyid(datdba) = any($1) from pg_database
                    where pg_get_userbyid(datdba) = any($1) or datname = any($2) or starts_with(datname, $3) or starts_with(datname, $4) order by 1
                    """, r => (Name: r.GetString(0), Own: r.GetBoolean(1)), ct, Owners,
                    new[] { TenantLogins.DatabaseName(code) }.Concat(EnvironmentTypes.Copies.Select(e => TenantLogins.EnvironmentDatabaseName(code, e))).ToArray(), $"erp_rb_{code}_", $"{TenantLogins.DatabaseName(code)}_mv").ConfigureAwait(false);

                // A database with the customer's name that belongs to somebody else was made by hand: a person must say what it is.
                if (found.Where(d => !d.Own).Select(d => d.Name).ToList() is { Count: > 0 } foreign)
                {
                    throw new DeletionStoppedException(OffboardingStops.ForeignDatabase, [.. foreign.Select(d => $"{cluster.Name}: {d}")]);
                }

                databases.AddRange(found.Select(d => (cluster, d.Name)));
                logins.AddRange((await PlatformDb.ReadAsync(server, null, "select rolname from pg_roles where rolname = any($1) order by 1", r => r.GetString(0), ct, (object)LoginNames).ConfigureAwait(false)).Select(l => (cluster, l)));
            }
        }

        return (databases, logins, skipped, addresses);
    }

    /// <summary>
    /// Files on hold by a person of the customer, counted in the database the registry says they work in; and whether they exchange files through a shared folder this host does not know. That database is opened
    /// by itself, never looked up among what was found (one server may be registered under two names), and when it cannot be read the deletion stops: "not counted" is never "none".
    /// </summary>
    public async Task<int> HeldAsync(Guid tenantId, CancellationToken ct)
    {
        await using var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false);
        var current = await PlatformDb.ReadAsync(cp, null, "select c.name, d.database_name from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id where d.tenant_id = $1 and d.env_type = 'production'",
            r => (Cluster: r.GetString(0), Database: r.GetString(1)), ct, tenantId).ConfigureAwait(false);
        if (current is not [var (name, database)])
        {
            throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
        }

        try
        {
            var cluster = await TenantProvisioner.ReadClusterAsync(cp, null, name, ct).ConfigureAwait(false);
            await using var customer = await _servers.OpenAdminAsync(cluster, database, ct).ConfigureAwait(false);
            var held = await PersonHolds.CountAsync(customer, ct).ConfigureAwait(false);
            return exchange.Root is null && await Sql.ScalarAsync<bool>(customer, null, "select exists (select 1 from itg.file_exchanges where transport = 'folder')", ct).ConfigureAwait(false)
                ? throw new DeletionStoppedException(OffboardingStops.ExchangeUnknown, "FileExchange:Root") : held;
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            throw new DeletionStoppedException(OffboardingStops.ServerUnreachable, $"{name}: {database}");
        }
    }

    /// <summary>One step. <paramref name="actor"/> is the person who started the deletion.</summary>
    public async Task StepAsync(string step, Guid tenantId, PlatformActor actor, CancellationToken ct)
    {
        switch (step)
        {
            case OffboardingSteps.Addresses:
                await AddressesAsync(tenantId, actor, ct).ConfigureAwait(false);
                break;
            case OffboardingSteps.Copies:
                await CopiesAsync(tenantId, actor, ct).ConfigureAwait(false);
                break;
            case OffboardingSteps.Databases:
                foreach (var (cluster, database) in (await ServersAsync(tenantId, ct).ConfigureAwait(false)).Databases)
                {
                    await using var server = await _servers.OpenAdminAsync(cluster, "postgres", ct, commandSeconds: 600).ConfigureAwait(false);
                    await Sql.ExecuteAsync(server, null, $"drop database if exists {Sql.Identifier(database)} with (force)", ct).ConfigureAwait(false);
                }

                break;
            case OffboardingSteps.Logins:
                foreach (var (cluster, login) in (await ServersAsync(tenantId, ct).ConfigureAwait(false)).Logins)
                {
                    await using var server = await _servers.OpenAdminAsync(cluster, "postgres", ct).ConfigureAwait(false);
                    await Sql.ExecuteAsync(server, null, $"drop role if exists {Sql.Identifier(login)}", ct).ConfigureAwait(false);
                }

                break;
            case OffboardingSteps.Files:
                foreach (var runtime in _runtimeCodes)
                {
                    await files.DestroyFolderAsync($"tenants/{runtime}/", ct).ConfigureAwait(false);
                }

                break;
            case OffboardingSteps.Exchange:
                foreach (var folder in ExchangeFolders.Where(Directory.Exists))
                {
                    Directory.Delete(folder, recursive: new DirectoryInfo(folder).LinkTarget is null); // a link is removed, never what it points at
                }

                break;
            case OffboardingSteps.Backups:
                foreach (var file in await BackupsAsync(ct).ConfigureAwait(false))
                {
                    File.Delete(Path.Combine(backupFolder, file));
                }

                break;
            case OffboardingSteps.Keys:
                foreach (var folder in SecretFolders)
                {
                    await secrets.RemoveFolderAsync(folder, ct).ConfigureAwait(false);
                }

                break;
            case OffboardingSteps.Registry:
                await RegistryDetailsAsync(tenantId, actor, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step), step, "No such step.");
        }
    }

    // ------------------------------------------------------------------ what there is

    private async Task<(List<(ClusterInfo Cluster, bool Needed)> Clusters, long Addresses)> RegistryAsync(Guid tenantId, CancellationToken ct)
    {
        await using var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false);
        var names = await PlatformDb.ReadAsync(cp, null, """
            select c.name, c.status <> 'retired' or exists (select 1 from cp.tenant_databases d where d.db_cluster_id = c.id and d.tenant_id = $1 and d.env_type = 'production') from cp.db_clusters c order by c.name
            """, r => (Name: r.GetString(0), Needed: r.GetBoolean(1)), ct, tenantId).ConfigureAwait(false);
        var clusters = new List<(ClusterInfo, bool)>();
        foreach (var (name, needed) in names)
        {
            clusters.Add((await TenantProvisioner.ReadClusterAsync(cp, null, name, ct).ConfigureAwait(false), needed));
        }

        return (clusters, await PlatformDb.ScalarAsync<long>(cp, null, "select count(*) from cp.tenant_domains where tenant_id = $1 and coalesce(domain_state, 'active') <> 'removed'", ct, tenantId).ConfigureAwait(false));
    }

    private async Task<long> FilesAsync(CancellationToken ct)
    {
        try
        {
            var count = 0L;
            foreach (var runtime in _runtimeCodes)
            {
                count += await files.CountFolderAsync($"tenants/{runtime}/", ct).ConfigureAwait(false);
            }

            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DeletionStoppedException(OffboardingStops.FilesUnreachable, e.GetType().Name);
        }
    }

    private async Task<long> SecretsAsync(CancellationToken ct)
    {
        try
        {
            var count = 0L;
            foreach (var folder in SecretFolders)
            {
                count += await secrets.CountFolderAsync(folder, ct).ConfigureAwait(false);
            }

            return count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DeletionStoppedException(OffboardingStops.SecretsUnreachable, e.GetType().Name);
        }
    }

    /// <summary>
    /// The customer's backups in the backup folder. Whose backup a file is, is written inside it, encrypted; a file that cannot be read is the customer's when its name says so (their code and a dash),
    /// and otherwise nobody can say whose it is: that stops the deletion.
    /// </summary>
    private async Task<List<string>> BackupsAsync(CancellationToken ct)
    {
        if (!Directory.Exists(backupFolder))
        {
            throw new DeletionStoppedException(OffboardingStops.BackupsUnreachable, "Backup:Folder");
        }

        List<string> paths;
        try
        {
            paths = [.. Directory.EnumerateFiles(backupFolder, "*.erpbak", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DeletionStoppedException(OffboardingStops.BackupsUnreachable, "Backup:Folder");
        }

        var own = new List<string>();
        var unreadable = new List<string>();
        foreach (var path in paths)
        {
            var name = Path.GetRelativePath(backupFolder, path);
            var file = Path.GetFileName(path);
            if (await BackupOwner.OfAsync(path, backupKey, ct).ConfigureAwait(false) is { } tenant)
            {
                if (_runtimeCodes.Contains(tenant, StringComparer.Ordinal))
                {
                    own.Add(name);
                }
            }
            else if (file.StartsWith(code + "-", StringComparison.Ordinal) || file.StartsWith($"env_{code}-", StringComparison.Ordinal))
            {
                own.Add(name);
            }
            else
            {
                unreadable.Add(name);
            }
        }

        return unreadable.Count == 0 ? own : throw new DeletionStoppedException(OffboardingStops.BackupUnreadable, [.. unreadable.Take(20)]);
    }

    // ------------------------------------------------------------------ steps in the registry

    /// <summary>From here on nobody reaches the customer: no address resolves, and no host or background job takes the database any more.</summary>
    private async Task AddressesAsync(Guid tenantId, PlatformActor actor, CancellationToken ct)
    {
        await using var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        // The rows stay as "removed", so no address is ever given to somebody else; a copy's address is tied to the customer first, because retiring the copy removes the addresses of its own.
        await PlatformDb.ExecuteAsync(cp, tx, """
            update cp.tenant_domains set domain_state = 'removed', removed_at = $2, verification_token = null, is_primary = false, tenant_database_id = null, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where tenant_id = $1 and coalesce(domain_state, 'active') <> 'removed'
            """, ct, tenantId, now, actor.Id).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(cp, tx, """
            update cp.tenant_databases set status = 'retired', maintenance_reason = null, maintenance_since = null, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where tenant_id = $1 and env_type = 'production' and status <> 'retired'
            """, ct, tenantId, now, actor.Id).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(cp, tx, """
            update cp.support_grants set status = 'revoked', revoked_at = $2, revoked_by = 'platform:deleted', updated_at = $2, updated_by = $3, row_version = row_version + 1
            where tenant_id = $1 and status in ('requested', 'approved')
            """, ct, tenantId, now, actor.Id).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task CopiesAsync(Guid tenantId, PlatformActor actor, CancellationToken ct)
    {
        List<string> live;
        await using (var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false))
        {
            live = await PlatformDb.ReadAsync(cp, null, "select env_type from cp.tenant_databases where tenant_id = $1 and env_type <> 'production' and status <> 'retired'", r => r.GetString(0), ct, tenantId).ConfigureAwait(false);
        }

        foreach (var env in live)
        {
            await copies.RetireAsync(actor, EnvironmentCodes.Of(code, env), "customer deleted", ct).ConfigureAwait(false);
        }
    }

    /// <summary>What the registry keeps about people of the customer beside its contract: test recipients and masking reports.</summary>
    private async Task RegistryDetailsAsync(Guid tenantId, PlatformActor actor, CancellationToken ct)
    {
        await using var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false);
        await PlatformDb.ExecuteAsync(cp, null, """
            update cp.tenant_databases set outbound_allowlist = null, masking_report = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where tenant_id = $1
            """, ct, tenantId, clock.UtcNow, actor.Id).ConfigureAwait(false);
    }
}

/// <summary>Files a person put on hold, told from the product's own holds by their reason (S1.97): a count, never a name or a reason.</summary>
internal static class PersonHolds
{
    public static async Task<int> CountAsync(NpgsqlConnection customer, CancellationToken ct) =>
        (await PlatformDb.ReadAsync(customer, null, "select legal_hold_reason, count(*) from doc.files where legal_hold and status <> 'deleted' group by 1", r => (Reason: r.IsDBNull(0) ? null : r.GetString(0), Count: r.GetInt64(1)), ct).ConfigureAwait(false))
        .Where(h => h.Reason is null || HoldReasons.Parts(h.Reason).Person is not null).Sum(h => (int)h.Count);
}

/// <summary>Reads only the beginning of an encrypted backup: the customer it was made of.</summary>
internal static class BackupOwner
{
    private sealed class FoundException(string tenant) : Exception
    {
        public string Tenant { get; } = tenant;
    }

    public static async Task<string?> OfAsync(string path, byte[] key, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read);
            await using var splitter = new ManifestSplitter(Stream.Null, m => throw new FoundException(m.Tenant));
            await BackupCipher.DecryptAsync(file, splitter, key, ct).ConfigureAwait(false);
            return null;
        }
        catch (FoundException e)
        {
            return e.Tenant;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
