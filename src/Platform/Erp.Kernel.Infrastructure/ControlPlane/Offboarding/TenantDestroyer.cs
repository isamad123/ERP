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

/// <summary>
/// What there is of a customer at this moment. <paramref name="Counts"/> by kind; the certificate says these numbers, and a kind nobody could look at is not among them. <paramref name="OtherFiles"/>: files in the
/// backup folder that are no backups of the product; nobody looked into them.
/// </summary>
internal sealed record Remains(IReadOnlyList<(ClusterInfo Cluster, string Database)> Databases, IReadOnlyList<(ClusterInfo Cluster, string Login)> Logins, IReadOnlyList<string> Backups, IReadOnlyList<string> SkippedServers,
    IReadOnlyDictionary<string, long> Counts, IReadOnlyList<string> OtherFiles);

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
        var exchanged = ExchangeFiles();
        await MarksAsync(exchanged > 0, ct).ConfigureAwait(false);
        var (databases, logins, skipped, addresses) = await ServersAsync(tenantId, ct).ConfigureAwait(false);
        var (backups, others) = await BackupsAsync(ct).ConfigureAwait(false);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            [OffboardingFound.Databases] = databases.Count, [OffboardingFound.Logins] = logins.Count, [OffboardingFound.Addresses] = addresses, [OffboardingFound.Files] = await FilesAsync(ct).ConfigureAwait(false),
            [OffboardingFound.Backups] = backups.Count, [OffboardingFound.Secrets] = await SecretsAsync(ct).ConfigureAwait(false),
        };
        if (exchanged is { } count)
        {
            counts[OffboardingFound.ExchangeFiles] = count;
        }

        return new Remains(databases, logins, backups, skipped, counts, others);
    }

    /// <summary>The file store, the backup folder and, where the customer has files in it, the exchange folder must carry this installation's mark: a customer's files are found by their code alone (R-3721).</summary>
    private async Task MarksAsync(bool exchanged, CancellationToken ct)
    {
        string id;
        await using (var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false))
        {
            id = await InstallationMark.IdAsync(cp, ct).ConfigureAwait(false);
        }

        foreach (var (place, unreachable, store) in new (string, string, Func<IFileStore>)[]
        {
            ("Files", OffboardingStops.FilesUnreachable, () => files), ("Backup:Folder", OffboardingStops.BackupsUnreachable, () => InstallationMark.Folder(backupFolder)),
            ("FileExchange:Root", OffboardingStops.ExchangeUnknown, () => InstallationMark.Folder(exchange.Root!)),
        }.Take(exchanged ? 3 : 2))
        {
            MarkState state;
            try
            {
                state = await InstallationMark.StateAsync(store(), id, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new DeletionStoppedException(unreachable, place);
            }

            if (state != MarkState.Own)
            {
                throw new DeletionStoppedException(state == MarkState.Foreign ? OffboardingStops.ForeignStore : OffboardingStops.UnmarkedStore, place);
            }
        }
    }

    /// <summary>The customer's files in the exchange folder; null when this host knows of no such folder, which is not the same as "none" (R-3729).</summary>
    private long? ExchangeFiles()
    {
        if (exchange.Root is null)
        {
            return null;
        }

        if (!Directory.Exists(exchange.Root))
        {
            throw new DeletionStoppedException(OffboardingStops.ExchangeUnknown, "FileExchange:Root"); // a share that is not mounted is not an empty folder
        }

        return ExchangeFolders.Where(Directory.Exists).Sum(f => new DirectoryInfo(f).LinkTarget is null ? Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories).LongCount() : 1);
    }

    private async Task<(List<(ClusterInfo Cluster, string Database)> Databases, List<(ClusterInfo Cluster, string Login)> Logins, List<string> Skipped, long Addresses)> ServersAsync(Guid tenantId, CancellationToken ct)
    {
        TenantCodes.Validate(code);
        var (clusters, addresses) = await RegistryAsync(tenantId, ct).ConfigureAwait(false);
        var databases = new Dictionary<(string Server, string Name), (ClusterInfo Cluster, bool May)>();
        var logins = new Dictionary<(string Server, string Name), (ClusterInfo Cluster, bool May)>();
        var skipped = new List<string>();
        foreach (var (cluster, needed) in clusters)
        {
            NpgsqlConnection server;
            try
            {
                server = await _servers.OpenServerAsync(cluster, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
            {
                if (needed)
                {
                    throw new DeletionStoppedException(e is InvalidOperationException ? OffboardingStops.ServerRights : OffboardingStops.ServerUnreachable, cluster.Name); // no login is stored for it, or it does not answer
                }

                skipped.Add(cluster.Name); // retired and switched off: the certificate says that it was not looked at
                continue;
            }

            await using (server.ConfigureAwait(false))
            {
                // One server registered under two names is one server: what is there counts once, and is removed under the name whose login may do it.
                var one = await ClusterAdministrator.ServerAsync(server, ct).ConfigureAwait(false);
                var found = await PlatformDb.ReadAsync(server, null, """
                    select datname, pg_get_userbyid(datdba) = any($1), pg_has_role(current_user, datdba, 'usage') from pg_database
                    where pg_get_userbyid(datdba) = any($1) or datname = any($2) or starts_with(datname, $3) or starts_with(datname, $4) order by 1
                    """, r => (Name: r.GetString(0), Own: r.GetBoolean(1), May: r.GetBoolean(2)), ct, Owners,
                    new[] { TenantLogins.DatabaseName(code) }.Concat(EnvironmentTypes.Copies.Select(e => TenantLogins.EnvironmentDatabaseName(code, e))).ToArray(), $"erp_rb_{code}_", $"{TenantLogins.DatabaseName(code)}_mv").ConfigureAwait(false);

                // A database with the customer's name that belongs to somebody else was made by hand: a person must say what it is.
                if (found.Where(d => !d.Own).Select(d => d.Name).ToList() is { Count: > 0 } foreign)
                {
                    throw new DeletionStoppedException(OffboardingStops.ForeignDatabase, [.. foreign.Select(d => $"{cluster.Name}: {d}")]);
                }

                found.ForEach(d => Note(databases, (one, d.Name), cluster, d.May));
                (await PlatformDb.ReadAsync(server, null, "select rolname, pg_has_role(current_user, oid, 'member with admin option') from pg_roles where rolname = any($1) order by 1",
                    r => (Name: r.GetString(0), May: r.GetBoolean(1)), ct, (object)LoginNames).ConfigureAwait(false)).ForEach(l => Note(logins, (one, l.Name), cluster, l.May));
            }
        }

        if (databases.Concat(logins).Where(f => !f.Value.May).Select(f => $"{f.Value.Cluster.Name}: {f.Key.Name}").ToList() is { Count: > 0 } withheld)
        {
            throw new DeletionStoppedException(OffboardingStops.ServerRights, [.. withheld.Take(20)]);
        }

        return ([.. databases.Select(d => (d.Value.Cluster, d.Key.Name))], [.. logins.Select(l => (l.Value.Cluster, l.Key.Name))], skipped, addresses);

        static void Note(Dictionary<(string, string), (ClusterInfo Cluster, bool May)> all, (string, string) what, ClusterInfo cluster, bool may)
        {
            if (!all.TryGetValue(what, out var before) || (may && !before.May))
            {
                all[what] = (cluster, may);
            }
        }
    }

    /// <summary>
    /// Files on hold by a person of the customer, counted in the database the registry says they work in; and whether they exchange files through a shared folder this host does not know. That database is opened
    /// by itself, never looked up among what was found (one server may be registered under two names), and when it cannot be read the deletion stops: "not counted" is never "none".
    /// </summary>
    public async Task<int> HeldAsync(Guid tenantId, CancellationToken ct)
    {
        await using var cp = await PlatformDb.OpenAsync(console, ct).ConfigureAwait(false);
        var current = await PlatformDb.ReadAsync(cp, null, "select c.name, d.database_name, d.app_secret_ref from cp.tenant_databases d join cp.db_clusters c on c.id = d.db_cluster_id where d.tenant_id = $1 and d.env_type = 'production'",
            r => (Cluster: r.GetString(0), Database: r.GetString(1), Secret: r.GetString(2)), ct, tenantId).ConfigureAwait(false);
        if (current is not [var (name, database, appSecretRef)])
        {
            throw new DeletionStoppedException(OffboardingStops.ConditionsChanged);
        }

        try
        {
            var cluster = await TenantProvisioner.ReadClusterAsync(cp, null, name, ct).ConfigureAwait(false);
            await using var customer = await _servers.OpenCustomerAsync(cluster, database, appSecretRef, ct).ConfigureAwait(false);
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
                    await using var server = await _servers.OpenServerAsync(cluster, ct, commandSeconds: 600).ConfigureAwait(false);
                    await Sql.ExecuteAsync(server, null, $"drop database if exists {Sql.Identifier(database)} with (force)", ct).ConfigureAwait(false);
                }

                break;
            case OffboardingSteps.Logins:
                foreach (var (cluster, login) in (await ServersAsync(tenantId, ct).ConfigureAwait(false)).Logins)
                {
                    await using var server = await _servers.OpenServerAsync(cluster, ct).ConfigureAwait(false);
                    await ClusterAdministrator.DropLoginAsync(server, cluster.Name, login, ct).ConfigureAwait(false);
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
                foreach (var file in (await BackupsAsync(ct).ConfigureAwait(false)).Own)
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
    /// The customer's backups in the backup folder. Every file is looked at: a backup of the product is known by its first bytes, whatever it is called, and whose it is stands encrypted inside it. One that cannot be
    /// opened stops the deletion, also when its name begins with the customer's code: another installation may have a customer of that code. So does a file that is called a backup of the product or carries the code in
    /// its name, and is none; the others that are none are named, because nobody looked into them.
    /// </summary>
    private async Task<(List<string> Own, List<string> Others)> BackupsAsync(CancellationToken ct)
    {
        if (!Directory.Exists(backupFolder))
        {
            throw new DeletionStoppedException(OffboardingStops.BackupsUnreachable, "Backup:Folder");
        }

        var (own, others, unknown) = (new List<string>(), new List<string>(), new List<string>());
        try
        {
            foreach (var path in Directory.EnumerateFiles(backupFolder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList())
            {
                var name = Path.GetRelativePath(backupFolder, path);
                if (name == InstallationMark.Key)
                {
                    continue;
                }

                var (kind, tenant) = await BackupOwner.OfAsync(path, backupKey, ct).ConfigureAwait(false);
                (kind switch
                {
                    BackupKind.Gone => [],
                    BackupKind.Backup when tenant is null => unknown,
                    BackupKind.Backup => _runtimeCodes.Contains(tenant!, StringComparer.Ordinal) ? own : [],
                    _ when name.EndsWith(".erpbak", StringComparison.OrdinalIgnoreCase) => unknown, // called a backup of the product, and cut off or damaged
                    _ => name.ToLowerInvariant().Split([.. name.ToLowerInvariant().Where(ch => !char.IsAsciiLetterOrDigit(ch)).Distinct()]).Contains(code, StringComparer.Ordinal) ? unknown : others,
                }).Add(name);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DeletionStoppedException(OffboardingStops.BackupsUnreachable, "Backup:Folder");
        }

        return unknown.Count == 0 ? (own, others) : throw new DeletionStoppedException(OffboardingStops.BackupUnreadable, [.. unknown.Take(20)]);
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

/// <summary>What a file in the backup folder is: a backup of the product, another file, or one that went away while it was looked at.</summary>
internal enum BackupKind
{
    Backup,
    Other,
    Gone,
}

/// <summary>Reads only the beginning of an encrypted backup: the customer it was made of.</summary>
internal static class BackupOwner
{
    private sealed class FoundException(string tenant) : Exception
    {
        public string Tenant { get; } = tenant;
    }

    /// <summary>
    /// The kind of a file and, for a backup, its customer (null when it cannot be opened). A backup that is being written has no readable beginning for a moment: it is asked again (R-3727). While it is still empty
    /// there is nothing in it.
    /// </summary>
    public static async Task<(BackupKind Kind, string? Tenant)> OfAsync(string path, byte[] key, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var writing = path.EndsWith(TenantBackup.BeingWritten, StringComparison.Ordinal);
                if (writing && new FileInfo(path).Length == 0)
                {
                    return (BackupKind.Gone, null);
                }

                if (!await BackupCipher.IsBackupAsync(path, ct).ConfigureAwait(false) && !writing)
                {
                    return (BackupKind.Other, null);
                }

                var tenant = await TenantAsync(path, key, ct).ConfigureAwait(false);
                if (tenant is not null || !writing || attempt == 20)
                {
                    return (BackupKind.Backup, tenant);
                }
            }
            catch (FileNotFoundException)
            {
                return (BackupKind.Gone, null);
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string?> TenantAsync(string path, byte[] key, CancellationToken ct)
    {
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using var splitter = new ManifestSplitter(Stream.Null, m => throw new FoundException(m.Tenant));
            await BackupCipher.DecryptAsync(file, splitter, key, ct).ConfigureAwait(false);
            return null;
        }
        catch (FoundException e)
        {
            return e.Tenant;
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            return null;
        }
    }
}
