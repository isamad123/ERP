using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Masking;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Masking;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Environments;

/// <summary>What the operator asks for when making a UAT or sandbox copy (slice S1.63b, Build item 6).</summary>
/// <param name="CustomerCode">The customer whose production database is copied.</param>
/// <param name="EnvType"><c>uat</c> or <c>sandbox</c>.</param>
/// <param name="Hosts">The copy's own host names; empty takes <c>{code}-{env}.</c> plus the rest of production's primary host.</param>
/// <param name="AdminEmail">The person who gets administrator rights in the copy (invited; also allowed to receive its e-mails).</param>
/// <param name="Allowlist">Further test recipients the copy may send e-mail to; nobody else ever receives one (item 8).</param>
/// <param name="SandboxDays">Days until a sandbox is retired (required for a sandbox, 1 to <see cref="EnvironmentService.MaxSandboxDays"/>; none for UAT).</param>
public sealed record EnvironmentRequest(string CustomerCode, string EnvType, IReadOnlyList<string> Hosts, string AdminEmail, IReadOnlyList<string> Allowlist, int? SandboxDays);

/// <summary>A copy that was made: its runtime code, database, hosts and the masking report.</summary>
public sealed record EnvironmentResult(string Code, string DatabaseName, IReadOnlyList<string> Hosts, DateTimeOffset SourceTakenAt, MaskingReport Report);

/// <summary>One database of a customer as the environment list shows it.</summary>
public sealed record EnvironmentRow(
    string Code, string CustomerCode, string EnvType, string Status, string DatabaseName, IReadOnlyList<string> Hosts, DateTimeOffset? SourceTakenAt, DateTimeOffset? MaskedAt,
    string? ProfileVersions, DateTimeOffset? ExpiresAt, int AllowlistCount, DateTimeOffset CreatedAt);

/// <summary>An environment request that cannot be served; <see cref="Code"/> is a stable key (console and command line).</summary>
public sealed class EnvironmentException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>Error keys of the environment service.</summary>
public static class EnvironmentErrors
{
    public const string Invalid = "errors.platform.environment.invalid";
    public const string TenantUnknown = "errors.platform.tenant_unknown";
    public const string TenantState = "errors.platform.tenant_state";
    public const string NotLicensed = "errors.platform.environment.not_licensed";
    public const string Exists = "errors.platform.environment.exists";
    public const string HostTaken = "errors.platform.environment.host_taken";
    public const string NotConfigured = "errors.platform.environment.not_configured";
    public const string Unknown = "errors.platform.environment.unknown";

    /// <summary>The copy is being made or retired at this moment (G31).</summary>
    public const string Busy = Application.ControlPlane.PlatformConsole.PlatformErrors.EnvironmentBusy;
}

/// <summary>
/// UAT and sandbox copies of a customer (slice S1.63b, Build item 6, FR-KRN-TEN-05; findings 5 and 6). A copy is a separate database (D-47) made from a fresh
/// backup of production restored on the same server, owned by its own logins (<see cref="TenantLogins.EnvironmentLoginName"/>), masked before it is ever served
/// (<see cref="MaskingEngine"/>: fails closed), with its own field and file keys (runtime code <c>code-uat</c>; production's keys are only read to mask), its
/// secrets cleared and its audit restarted by the masking profile, its own host names, the customer's entitlement (no extra licensed users: the licence loop
/// runs for production only) and an outbound allow-list (nothing is sent to anyone else). A sandbox carries its expiry and is retired by
/// <see cref="ExpireAsync"/>. The backup file of the copy is deleted as soon as it is restored; production is only read. Every step is in the platform audit
/// and in both customer databases' security events. A failure retires the half-made copy and drops its database: nothing unmasked is ever left behind.
/// </summary>
public sealed class EnvironmentService(ControlPlaneOptions options, ISecretStore secrets, IClock clock, MigrationSet migrations, IReadOnlyList<AuditedTable> classification,
    IFileStore? files, string? backupFolder, byte[]? backupKey, string? postgresBin)
{
    public const int MaxSandboxDays = 90;

    public static readonly IReadOnlyList<string> Steps = ["register", "backup", "restore", "rehome", "keys", "mask", "admin", "activate"];

    /// <summary>The addon key that allows copies (D-24 catalogue, slice S1.63b).</summary>
    public const string EntitlementKey = "platform.environments";

    public async Task<EnvironmentResult> CreateAsync(PlatformActor actor, EnvironmentRequest request, IProvisioningProgress? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(request);
        if (backupFolder is not { Length: > 0 } || backupKey is not { Length: > 0 })
        {
            throw new EnvironmentException(EnvironmentErrors.NotConfigured, "Backup:Folder and the backup key are needed to copy a customer.");
        }

        var (code, env) = Checked(request);
        await using var claim = await EnvironmentClaim.TryAsync(options, EnvironmentCodes.Of(code, env), cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentException(EnvironmentErrors.Busy, $"The {env} copy of {code} is being made or retired at this moment.");
        _ = await ClearInterruptedAsync(actor, code, env, null, cancellationToken).ConfigureAwait(false);
        var plan = await RegisterAsync(actor, request, code, env, claim, cancellationToken).ConfigureAwait(false);
        await StepAsync(actor, plan, "register", progress, cancellationToken).ConfigureAwait(false);
        var backupFile = Path.Combine(backupFolder, $"env_{plan.Code}_{clock.UtcNow:yyyyMMddHHmmss}_{Guid.CreateVersion7(clock.UtcNow):N}.erpbak");
        var admin = new ClusterAdministrator(secrets);
        var step = "backup";
        try
        {
            // What an earlier copy left when it could not be removed (its row is retired): this run's row and claim say that the name is nobody else's.
            await DropAsync(plan.Cluster, plan.DatabaseName, cancellationToken).ConfigureAwait(false);
            await RemoveStorageAsync(plan.CustomerCode, plan.EnvType, cancellationToken).ConfigureAwait(false);
            var backup = new TenantBackup(options, secrets, clock, postgresBin);
            await backup.BackupAsync(actor, plan.CustomerCode, backupFile, backupKey, cancellationToken).ConfigureAwait(false);
            var takenAt = clock.UtcNow;
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "restore";
            var verification = await backup.RestoreAsync(actor, plan.CustomerCode, backupFile, plan.DatabaseName, backupKey, cancellationToken).ConfigureAwait(false);
            if (!verification.Verified)
            {
                throw new InvalidOperationException("The restored copy differs from the backup in: " + string.Join(", ", verification.Differences));
            }

            DeleteQuietly(backupFile); // an unmasked file is kept no longer than needed
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "rehome";
            await RehomeAsync(admin, plan, cancellationToken).ConfigureAwait(false);
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "keys";
            await TenantFieldKeys.EnsureAsync(secrets, plan.Code, cancellationToken).ConfigureAwait(false);
            await TenantFileKeys.EnsureAsync(secrets, plan.Code, cancellationToken).ConfigureAwait(false);
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "mask";
            var report = await MaskAsync(admin, plan, cancellationToken).ConfigureAwait(false);
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "admin";
            await AdminAsync(plan, takenAt, report, cancellationToken).ConfigureAwait(false);
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);

            step = "activate";
            await ActivateAsync(actor, plan, takenAt, report, cancellationToken).ConfigureAwait(false);
            await StepAsync(actor, plan, step, progress, cancellationToken).ConfigureAwait(false);
            return new EnvironmentResult(plan.Code, plan.DatabaseName, plan.Hosts, takenAt, report);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DeleteQuietly(backupFile);
            await AbandonAsync(actor, plan, step, ex, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(backupFile);
            await AbandonAsync(actor, plan, step, null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private sealed record Plan(
        Guid TenantId, string CustomerCode, string EnvType, string Code, Guid DatabaseId, Guid ProductionDatabaseId, string DatabaseName, string AppSecretRef,
        ClusterInfo Cluster, IReadOnlyList<string> Hosts, string AdminEmail, IReadOnlyList<string> Allowlist, DateTimeOffset? ExpiresAt, IReadOnlySet<string> Modules,
        EnvironmentClaim Claim);

    // ------------------------------------------------------------------ register

    /// <summary>The customer code and the kind of copy, checked before anything is asked of a database.</summary>
    private static (string Code, string Env) Checked(EnvironmentRequest request)
    {
        var code = request.CustomerCode?.Trim().ToLowerInvariant() ?? string.Empty;
        try
        {
            TenantCodes.Validate(code);
        }
        catch (ArgumentException)
        {
            throw new EnvironmentException(EnvironmentErrors.TenantUnknown, "Unknown customer code.");
        }

        var env = request.EnvType?.Trim().ToLowerInvariant();
        if (env is null || !EnvironmentTypes.Copies.Contains(env, StringComparer.Ordinal))
        {
            throw new EnvironmentException(EnvironmentErrors.Invalid, "The environment is uat or sandbox.");
        }

        return (code, env);
    }

    /// <summary>
    /// A copy whose making was cut off (the host stopped) still says <c>creating</c>. The caller holds the copy's claim, so nobody is making it: what is left of it
    /// (perhaps an unmasked database) is dropped and its row retired, and the audit says so (G31, line A37). Does nothing when there is none.
    /// </summary>
    private async Task<bool> ClearInterruptedAsync(PlatformActor actor, string code, string env, string? retireReason, CancellationToken ct)
    {
        (Guid Id, Guid Tenant, string Cluster)? left;
        ClusterInfo? cluster = null;
        await using (var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false))
        {
            left = (await ReadAsync(cp, null, """
                select d.id, t.id, c.name from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id join cp.db_clusters c on c.id = d.db_cluster_id
                where t.code = $1 and d.env_type = $2 and d.status = 'creating'
                """, r => ((Guid Id, Guid Tenant, string Cluster)?)(r.GetGuid(0), r.GetGuid(1), r.GetString(2)), ct, code, env).ConfigureAwait(false)).FirstOrDefault();
            if (left is { } found)
            {
                cluster = await TenantProvisioner.ReadClusterAsync(cp, null, found.Cluster, ct).ConfigureAwait(false);
            }
        }

        if (left is not { } row || cluster is null)
        {
            return false;
        }

        var database = TenantLogins.EnvironmentDatabaseName(code, env);
        await DropAsync(cluster, database, ct).ConfigureAwait(false);
        await DropLoginsAsync(cluster, code, env, ct).ConfigureAwait(false);
        await RemoveStorageAsync(code, env, ct).ConfigureAwait(false);
        await using var after = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
        await using var tx = await after.BeginTransactionAsync(ct).ConfigureAwait(false);
        await RetireRowAsync(after, tx, actor, row.Id, ct).ConfigureAwait(false);
        await (retireReason is null
            ? PlatformAudit.WriteAsync(after, tx, clock, actor, "tenant.environment.create.interrupted", row.Tenant, new { code, environment = env, database }, ct)
            : PlatformAudit.WriteAsync(after, tx, clock, actor, "tenant.environment.retire", row.Tenant, new { code, environment = env, database, reason = retireReason }, ct)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The copy's hosts stop answering and its row is retired; the row stays as the history of the copy.</summary>
    private async Task RetireRowAsync(NpgsqlConnection cp, NpgsqlTransaction tx, PlatformActor actor, Guid databaseId, CancellationToken ct)
    {
        await Sql.ExecuteAsync(cp, tx, "delete from cp.tenant_domains where tenant_database_id = $1", ct, databaseId).ConfigureAwait(false);
        await Sql.ExecuteAsync(cp, tx, "update cp.tenant_databases set status = 'retired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status <> 'retired'", ct,
            databaseId, clock.UtcNow, actor.Id).ConfigureAwait(false);
    }

    private async Task<Plan> RegisterAsync(PlatformActor actor, EnvironmentRequest request, string code, string env, EnvironmentClaim claim, CancellationToken ct)
    {
        if (env == EnvironmentTypes.Sandbox ? request.SandboxDays is not (>= 1 and <= MaxSandboxDays) : request.SandboxDays is not null)
        {
            throw new EnvironmentException(EnvironmentErrors.Invalid, $"A sandbox needs its days (1 to {MaxSandboxDays}); a UAT copy has none.");
        }

        var adminEmail = request.AdminEmail?.Trim().ToLowerInvariant() ?? string.Empty;
        var allowlist = (request.Allowlist ?? []).Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Append(adminEmail).Distinct(StringComparer.Ordinal).ToList();
        if (!PlatformConsole.PlatformEmails.IsValid(adminEmail) || allowlist.Count > 50 || allowlist.Any(a => !PlatformConsole.PlatformEmails.IsValid(a)))
        {
            throw new EnvironmentException(EnvironmentErrors.Invalid, "The administrator's e-mail and every test recipient must be valid addresses (at most 50).");
        }

        await using var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        var production = await TenantDirectory.ReadAsync(cp, TenantDirectory.SelectTenant + " where t.code = $1", code, ct).ConfigureAwait(false)
            ?? throw new EnvironmentException(EnvironmentErrors.TenantUnknown, $"Customer {code} is not registered.");
        if (production.Status != "active" || production.DatabaseStatus != "ready")
        {
            throw new EnvironmentException(EnvironmentErrors.TenantState, $"Customer {code} is {production.Status} with a database {production.DatabaseStatus}; only an active customer with a ready database is copied.");
        }

        var current = production.Entitlements.FirstOrDefault(e => e.Status is not ("superseded" or "scheduled"));
        if (current is null || !EntitlementCatalogs.Parse(current.ClaimsJson).HasAddon(EntitlementKey))
        {
            throw new EnvironmentException(EnvironmentErrors.NotLicensed, $"Customer {code}'s licence does not include {EntitlementKey}.");
        }

        if (await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.tenant_databases where tenant_id = $1 and env_type = $2 and status <> 'retired')", ct, production.TenantId, env).ConfigureAwait(false))
        {
            throw new EnvironmentException(EnvironmentErrors.Exists, $"Customer {code} already has a {env} copy; retire it first.");
        }

        var primary = await Sql.ScalarAsync<string>(cp, tx, "select host from cp.tenant_domains where tenant_id = $1 and tenant_database_id is null order by is_primary desc, host limit 1", ct, production.TenantId).ConfigureAwait(false);
        var hosts = (request.Hosts ?? []).Select(h => HostNames.Normalize(h) ?? throw new EnvironmentException(EnvironmentErrors.Invalid, $"'{h}' is not a valid host name.")).Distinct(StringComparer.Ordinal).ToList();
        if (hosts.Count == 0)
        {
            hosts.Add(DefaultHost(primary, code, env) ?? throw new EnvironmentException(EnvironmentErrors.Invalid, "Name the copy's host name."));
        }

        if (await Sql.ScalarAsync<bool>(cp, tx, "select exists (select 1 from cp.tenant_domains where host = any($1))", ct, (object)hosts.ToArray()).ConfigureAwait(false))
        {
            throw new EnvironmentException(EnvironmentErrors.HostTaken, "A host name of the copy is already in use.");
        }

        var clusterName = await Sql.ScalarAsync<string>(cp, tx, "select c.name from cp.db_clusters c join cp.tenant_databases d on d.db_cluster_id = c.id where d.id = $1", ct, production.TenantDatabaseId).ConfigureAwait(false);
        var cluster = await TenantProvisioner.ReadClusterAsync(cp, tx, clusterName!, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var database = TenantLogins.EnvironmentDatabaseName(code, env);
        var runtime = EnvironmentCodes.Of(code, env);
        DateTimeOffset? expires = env == EnvironmentTypes.Sandbox ? now.AddDays(request.SandboxDays!.Value) : null;
        await Sql.ExecuteAsync(cp, tx, """
            insert into cp.tenant_databases (id, tenant_id, db_cluster_id, env_type, database_name, app_secret_ref, status, parent_tenant_database_id, outbound_allowlist, expires_at,
                created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 'creating', $7, $8, $9, $10, $11, $10, $11)
            """, ct, id, production.TenantId, cluster.Id, env, database, "tenant/" + runtime, production.TenantDatabaseId,
            new JsonPayload(JsonSerializer.Serialize(allowlist)), expires, now, actor.Id).ConfigureAwait(false);
        foreach (var host in hosts)
        {
            await Sql.ExecuteAsync(cp, tx, """
                insert into cp.tenant_domains (id, tenant_id, host, is_primary, tenant_database_id, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                """, ct, Guid.CreateVersion7(now), production.TenantId, host, host == hosts[0], id, now, actor.Id).ConfigureAwait(false);
        }

        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.environment.create.start", production.TenantId,
            new { code, environment = env, database, hosts, allowlist = allowlist.Count, expires_at = expires }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new Plan(production.TenantId, code, env, runtime, id, production.TenantDatabaseId, database, "tenant/" + runtime, cluster, hosts, adminEmail, allowlist, expires,
            production.InstalledModules, claim);
    }

    /// <summary><c>acme.erp.example</c> → <c>acme-uat.erp.example</c>: the copy's environment added to the first label of production's primary host.</summary>
    public static string? DefaultHost(string? productionHost, string code, string env)
    {
        if (productionHost is null || productionHost.IndexOf('.', StringComparison.Ordinal) is var dot && dot <= 0)
        {
            return null;
        }

        return productionHost[..dot] + "-" + env + productionHost[dot..];
    }

    // ------------------------------------------------------------------ rehome: the copy's own logins

    /// <summary>
    /// Gives the restored copy to its own logins: every object production's owner login owns in the copy is handed to the copy's owner login (objects of
    /// extensions stay with the extension), the database's default privileges are given again for the copy's owner, and only the copy's logins may connect.
    /// <c>reassign owned</c> is not used: it would also hand over production's database, which the same login owns. Production's owner hands them over itself
    /// (R-3771): for that time it is a member of the copy's owner.
    /// </summary>
    private async Task RehomeAsync(ClusterAdministrator admin, Plan plan, CancellationToken ct)
    {
        string Login(string kind) => TenantLogins.EnvironmentLoginName(plan.CustomerCode, plan.EnvType, kind);
        var productionOwner = TenantLogins.LoginName(plan.CustomerCode, TenantLogins.Owner);
        var copyOwner = Login(TenantLogins.Owner);
        await using (var server = await admin.OpenServerAsync(plan.Cluster, ct).ConfigureAwait(false))
        {
            await admin.EnsureLoginsAsync(server, plan.Cluster.Name, plan.AppSecretRef, Login, ct).ConfigureAwait(false);
            await Sql.ExecuteAsync(server, null, $"alter database {Sql.Identifier(plan.DatabaseName)} owner to {Sql.Identifier(copyOwner)}", ct).ConfigureAwait(false);
            await ClusterAdministrator.GrantDatabaseAsync(server, plan.DatabaseName, Login, ct).ConfigureAwait(false);
            await Sql.ExecuteAsync(server, null, $"grant {Sql.Identifier(copyOwner)} to {Sql.Identifier(productionOwner)} with inherit true, set true, admin false", ct).ConfigureAwait(false);
            try
            {
                await HandOverAsync(admin, plan, productionOwner, copyOwner, ct).ConfigureAwait(false);
            }
            finally
            {
                await Sql.ExecuteAsync(server, null, $"revoke {Sql.Identifier(copyOwner)} from {Sql.Identifier(productionOwner)}", CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task HandOverAsync(ClusterAdministrator admin, Plan plan, string productionOwner, string copyOwner, CancellationToken ct)
    {
        await using var copy = await admin.OpenCustomerAsync(plan.Cluster, plan.DatabaseName, "tenant/" + plan.CustomerCode, ct).ConfigureAwait(false);
        var statements = new List<string>();
        await using (var command = Sql.Command(copy, null, """
            with owner as (select oid from pg_roles where rolname = $1),
            extension_member as (select objid, classid from pg_depend where deptype = 'e')
            select 'alter schema ' || quote_ident(n.nspname) || ' owner to ' || quote_ident($2)
            from pg_namespace n, owner o where n.nspowner = o.oid
            union all
            select 'alter ' || case c.relkind when 'v' then 'view' when 'm' then 'materialized view' when 'S' then 'sequence' when 'f' then 'foreign table' else 'table' end
                   || ' ' || quote_ident(n.nspname) || '.' || quote_ident(c.relname) || ' owner to ' || quote_ident($2)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace, owner o
            where c.relowner = o.oid and c.relkind in ('r', 'p', 'v', 'm', 'S', 'f')
              and not exists (select 1 from extension_member e where e.objid = c.oid and e.classid = 'pg_class'::regclass)
              and not (c.relkind = 'S' and exists (select 1 from pg_depend d where d.objid = c.oid and d.classid = 'pg_class'::regclass and d.deptype in ('a', 'i')))
            union all
            select 'alter routine ' || p.oid::regprocedure::text || ' owner to ' || quote_ident($2)
            from pg_proc p, owner o
            where p.proowner = o.oid and not exists (select 1 from extension_member e where e.objid = p.oid and e.classid = 'pg_proc'::regclass)
            union all
            select 'alter type ' || t.oid::regtype::text || ' owner to ' || quote_ident($2)
            from pg_type t, owner o
            where t.typowner = o.oid and t.typtype in ('e', 'd', 'r', 'm') and t.typelem = 0
              and not exists (select 1 from extension_member e where e.objid = t.oid and e.classid = 'pg_type'::regclass)
            """, [productionOwner, copyOwner]))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                statements.Add(reader.GetString(0)); // names come quoted from the catalogue (quote_ident, regprocedure, regtype)
            }
        }

        // Default privileges production's owner set (new sequences of cfg readable by the backup login, R-538): the same for the copy's owner, and production's
        // owner's own taken away, so the copy keeps nothing that depends on production's login.
        await using (var command = Sql.Command(copy, null, """
            with entry as (
                select coalesce(' in schema ' || quote_ident(n.nspname), '') as schema_part, a.privilege_type,
                       case d.defaclobjtype when 'r' then 'tables' when 'S' then 'sequences' when 'f' then 'functions' when 'T' then 'types' when 'n' then 'schemas' end as kind,
                       case when a.grantee = 0 then 'public' else quote_ident(pg_get_userbyid(a.grantee)) end as grantee
                from pg_default_acl d left join pg_namespace n on n.oid = d.defaclnamespace, aclexplode(d.defaclacl) a
                where d.defaclrole = (select oid from pg_roles where rolname = $1) and a.grantee <> d.defaclrole)
            select 'alter default privileges for role ' || quote_ident($2) || schema_part || ' grant ' || privilege_type || ' on ' || kind || ' to ' || grantee from entry
            union all
            select 'alter default privileges for role ' || quote_ident($1) || schema_part || ' revoke ' || privilege_type || ' on ' || kind || ' from ' || grantee from entry
            """, [productionOwner, copyOwner]))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                statements.Add(reader.GetString(0));
            }
        }

        foreach (var statement in statements)
        {
            await Sql.ExecuteAsync(copy, null, statement, ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ mask

    private async Task<MaskingReport> MaskAsync(ClusterAdministrator admin, Plan plan, CancellationToken ct)
    {
        var profiles = await RecordProfilesAsync(plan.Modules, ct).ConfigureAwait(false);
        var productionKey = await KeyAsync(TenantFieldKeys.Reference(plan.CustomerCode), ct).ConfigureAwait(false);
        var copyKey = await KeyAsync(TenantFieldKeys.Reference(plan.Code), ct).ConfigureAwait(false);
        var copyFileKey = await KeyAsync(TenantFileKeys.Reference(plan.Code), ct).ConfigureAwait(false);
        var productionFileKey = await KeyAsync(TenantFileKeys.Reference(plan.CustomerCode), ct).ConfigureAwait(false);
        if (productionKey.SequenceEqual(copyKey) || copyFileKey.SequenceEqual(productionFileKey))
        {
            throw new InvalidOperationException("The copy's keys are production's; a copy never reuses production's keys (finding 6).");
        }

        // S1.74a2 (R-1380): production values may use any readable version of production's field key.
        var inputs = new MaskingInputs(profiles, [.. plan.Modules, MigrationSet.Kernel], classification,
            await TenantFieldKeys.LoadAsync(secrets, plan.CustomerCode, ct).ConfigureAwait(false), new AesGcmFieldEncryptor(copyKey, TenantFieldKeys.KeyVersion), copyFileKey, files, plan.Code);
        // S1.76c (R-1815): one statement of the masking or of the scan after it reads a whole table; at 10,000 employees that took longer than the driver's 30 seconds and the copy was refused.
        var copyOwner = TenantLogins.EnvironmentLoginName(plan.CustomerCode, plan.EnvType, TenantLogins.Owner);
        var secret = MaskingValues.NewSecret();
        try
        {
            await using (var server = await admin.OpenServerAsync(plan.Cluster, ct).ConfigureAwait(false))
            {
                await ClusterAdministrator.MayHoldTriggersAsync(server, plan.Cluster.Name, copyOwner, allow: true, ct).ConfigureAwait(false);
            }

            await using var copy = await admin.OpenCustomerAsync(plan.Cluster, plan.DatabaseName, plan.AppSecretRef, ct, MaskingEngine.StatementSeconds).ConfigureAwait(false);
            return await new MaskingEngine(secret).RunAsync(copy, inputs, ct).ConfigureAwait(false);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret); // the per-copy secret is never kept
            await using var ended = await admin.OpenServerAsync(plan.Cluster, CancellationToken.None).ConfigureAwait(false);
            await ClusterAdministrator.MayHoldTriggersAsync(ended, plan.Cluster.Name, copyOwner, allow: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<byte[]> KeyAsync(string reference, CancellationToken ct) =>
        Convert.FromBase64String(await secrets.GetAsync(reference, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"The key {reference} is missing."));

    /// <summary>
    /// The shipped profile of each installed module (<c>Access/masking-profile.json</c>), recorded in cp.masking_profiles by version; a recorded version whose
    /// file changed is refused (a changed rule set is a new version). Returns the profiles as recorded.
    /// </summary>
    public async Task<IReadOnlyList<MaskingProfile>> RecordProfilesAsync(IEnumerable<string> modules, CancellationToken ct)
    {
        var profiles = migrations.AccessFolders(modules)
            .Select(f => Path.Combine(f, "masking-profile.json"))
            .Where(File.Exists)
            .Select(f => MaskingProfile.Parse(File.ReadAllText(f)))
            .ToList();
        await using var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        foreach (var profile in profiles)
        {
            var recorded = await Sql.ScalarAsync<string>(cp, null, "select checksum from cp.masking_profiles where module_id = $1 and version = $2", ct, profile.Module, profile.Version).ConfigureAwait(false);
            if (recorded is null)
            {
                var json = await File.ReadAllTextAsync(migrations.AccessFolders([profile.Module]).Select(f => Path.Combine(f, "masking-profile.json")).First(p => File.Exists(p) && MaskingProfile.Parse(File.ReadAllText(p)).Module == profile.Module), ct).ConfigureAwait(false);
                await Sql.ExecuteAsync(cp, null, """
                    insert into cp.masking_profiles (id, module_id, version, rules, checksum, released_at, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, $6, $6, $7, $6, $7) on conflict (module_id, version) do nothing
                    """, ct, Guid.CreateVersion7(now), profile.Module, profile.Version, new JsonPayload(json), profile.Checksum, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
            }
            else if (recorded != profile.Checksum)
            {
                throw new InvalidOperationException($"Masking profile {profile.Module} v{profile.Version} changed after it was recorded; a changed profile is a new version.");
            }
        }

        return profiles;
    }

    // ------------------------------------------------------------------ admin and activate

    /// <summary>The copy's administrator (invited, the same as provisioning does) and the first entries of the copy's new audit; production's audit says a copy was made.</summary>
    private async Task AdminAsync(Plan plan, DateTimeOffset takenAt, MaskingReport report, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var seed = BaselineSeed.Current;
        var system = BaselineSeed.SystemUserId;
        await using (var copy = await OpenAsync(plan.Cluster, plan.DatabaseName, plan.AppSecretRef, ct).ConfigureAwait(false))
        await using (var tx = await copy.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            var companyId = await Sql.ScalarAsync<Guid?>(copy, tx, "select id from org.companies where not is_deleted order by created_at limit 1", ct).ConfigureAwait(false);
            await Sql.ExecuteAsync(copy, tx, """
                insert into iam.users (id, username, email, display_name, default_company_id, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
                select $1, $2, $2, $3, $4, $5, $6, false, 'invited', $7, $8, $7, $8
                where not exists (select 1 from iam.users where lower(email) = $2 or lower(username) = $2)
                """, ct, Guid.CreateVersion7(now), plan.AdminEmail, "Administrator (" + plan.EnvType + ")", companyId, seed.UserDefaultsValue.Language, seed.UserDefaultsValue.TimeZone, now, system).ConfigureAwait(false);
            await Sql.ExecuteAsync(copy, tx, """
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select $1, u.id, r.id, null, 'environment copy', $2, $3, $4, $3, $4
                from iam.users u, iam.roles r
                where lower(u.email) = $5 and not u.is_deleted and lower(r.code) = lower($6) and not r.is_deleted
                  and not exists (select 1 from iam.user_roles x where x.user_id = u.id and x.role_id = r.id)
                """, ct, Guid.CreateVersion7(now), DateOnly.FromDateTime(now.UtcDateTime), now, system, plan.AdminEmail, seed.AdminRole).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(copy, tx, new SecurityEventRecord(now, "environment.created", "platform", plan.Code, Severities.Info,
                new JsonObject { ["environment"] = plan.EnvType, ["copied_at"] = takenAt, ["masking_profiles"] = report.ProfileVersions, ["files_replaced"] = report.FilesReplaced }, system), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        await using var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
        var production = await TenantDirectory.FindByDatabaseIdAsync(cp, plan.ProductionDatabaseId, ct).ConfigureAwait(false);
        if (production is not null)
        {
            await using var prod = await TenantProvisioner.OpenTenantAsync(secrets, production, TenantLogins.Owner, ct).ConfigureAwait(false);
            await AuditDb.AppendSecurityEventAsync(prod, null, new SecurityEventRecord(now, "environment.copied", "platform", plan.Code, Severities.Info,
                new JsonObject { ["environment"] = plan.EnvType, ["hosts"] = new JsonArray([.. plan.Hosts.Select(h => (JsonNode)h)]), ["masked"] = true }, system), ct).ConfigureAwait(false);
        }
    }

    private async Task ActivateAsync(PlatformActor actor, Plan plan, DateTimeOffset takenAt, MaskingReport report, CancellationToken ct)
    {
        await using var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
        await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        // The copy runs production's module versions (it is production's schema); the fleet migrates it like any database from here on.
        await Sql.ExecuteAsync(cp, tx, """
            insert into cp.tenant_module_versions (id, tenant_database_id, module_id, installed_version, installed_at, files_count, files_digest, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), $2, m.module_id, m.installed_version, m.installed_at, m.files_count, m.files_digest, $3, $4, $3, $4
            from cp.tenant_module_versions m where m.tenant_database_id = $1
            on conflict (tenant_database_id, module_id) do nothing
            """, ct, plan.ProductionDatabaseId, plan.DatabaseId, now, actor.Id).ConfigureAwait(false);
        var opened = await Sql.ExecuteAsync(cp, tx, """
            update cp.tenant_databases d set status = 'ready', masked_at = $2, masking_profile_version = $3, masking_report = $4, source_taken_at = $5,
                schema_version = p.schema_version, updated_at = $2, updated_by = $6, row_version = d.row_version + 1
            from cp.tenant_databases p where d.id = $1 and p.id = $7 and d.status = 'creating'
            """, ct, plan.DatabaseId, now, report.ProfileVersions, new JsonPayload(JsonSerializer.Serialize(report, JsonSerializerOptions.Web)), takenAt, actor.Id, plan.ProductionDatabaseId).ConfigureAwait(false);
        if (opened != 1)
        {
            throw new InvalidOperationException("The copy's row is no longer the one being made; nothing is opened.");
        }

        await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.environment.create", plan.TenantId,
            new { code = plan.CustomerCode, environment = plan.EnvType, database = plan.DatabaseName, profiles = report.ProfileVersions, tables = report.Tables.Count, files = report.FilesReplaced, sampled = report.SampledValues, scanned = report.TablesScanned }, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A failed or cancelled copy: its database is dropped, its row retired and its hosts removed, so nothing half-masked is ever served.</summary>
    private async Task AbandonAsync(PlatformActor actor, Plan plan, string step, Exception? error, CancellationToken ct)
    {
        var removed = false;
        try
        {
            // Only while the row is still this run's: another run may have cleared it away and be making its own copy under the same name (the claim was lost).
            bool mine;
            await using (var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false))
            {
                mine = await Sql.ScalarAsync<bool>(cp, null, "select exists (select 1 from cp.tenant_databases where id = $1 and status <> 'retired')", ct, plan.DatabaseId).ConfigureAwait(false);
            }

            if (mine)
            {
                await DropAsync(plan.Cluster, plan.DatabaseName, ct).ConfigureAwait(false);
                await DropLoginsAsync(plan.Cluster, plan.CustomerCode, plan.EnvType, ct).ConfigureAwait(false);
                await RemoveStorageAsync(plan.CustomerCode, plan.EnvType, ct).ConfigureAwait(false);
            }

            removed = true;
        }
        finally
        {
            await using var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false);
            await using var tx = await cp.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (removed)
            {
                await RetireRowAsync(cp, tx, actor, plan.DatabaseId, ct).ConfigureAwait(false);
            } // else the row goes on saying "creating": what is left may be unmasked, so the page shows it and "Retire" or the next copy removes it (review G31 L1)

            // R-675 style: the problem's kind and, for a refused masking pass, the table and column names only; never a value or the database's message.
            var problems = error is MaskingRefusedException refused ? refused.Problems.Take(50).ToList() : null;
            await PlatformAudit.WriteAsync(cp, tx, clock, actor.Id, "tenant.environment.create.failed", plan.TenantId,
                new { code = plan.CustomerCode, environment = plan.EnvType, step, error = error is null ? "cancelled" : error is MaskingRefusedException ? "masking_refused" : error.GetType().Name, problems },
                PlatformAudit.Failed, null, null, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ retire, expire, list

    /// <summary>Retires a copy: its hosts stop answering at once, its database is dropped and its logins removed. Production is never touched.</summary>
    public async Task RetireAsync(PlatformActor actor, string runtimeCode, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var (customer, env) = EnvironmentCodes.Split(runtimeCode?.Trim().ToLowerInvariant() ?? string.Empty);
        if (env is null || string.IsNullOrWhiteSpace(reason))
        {
            throw new EnvironmentException(EnvironmentErrors.Unknown, "Name a UAT or sandbox copy (code-uat, code-sandbox) and a reason.");
        }

        // G31 (A37): a copy that says "creating" is retired only when nobody is making it (the host that made it stopped); its claim tells.
        await using var claim = await EnvironmentClaim.TryAsync(options, EnvironmentCodes.Of(customer, env), cancellationToken).ConfigureAwait(false)
            ?? throw new EnvironmentException(EnvironmentErrors.Busy, $"{runtimeCode} is being made or retired at this moment.");
        // A copy that was cut off can still hold production's values: it is removed first and called retired afterwards, so that whatever goes wrong the page still shows it and it can be retired
        // again (review G31 L1).
        if (await ClearInterruptedAsync(actor, customer, env, reason.Trim(), cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        Guid databaseId, tenantId;
        string database;
        ClusterInfo cluster;
        await using (var cp = await OpenControlPlaneAsync(cancellationToken).ConfigureAwait(false))
        await using (var tx = await cp.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var rows = await ReadAsync(cp, tx, """
                select d.id, t.id, d.database_name, c.name from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id join cp.db_clusters c on c.id = d.db_cluster_id
                where t.code = $1 and d.env_type = $2 and d.status in ('ready', 'migrating', 'maintenance') for update of d
                """, r => (Id: r.GetGuid(0), Tenant: r.GetGuid(1), Database: r.GetString(2), Cluster: r.GetString(3)), cancellationToken, customer, env).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                throw new EnvironmentException(EnvironmentErrors.Unknown, $"{runtimeCode} is not a copy that can be retired.");
            }

            (databaseId, tenantId, database) = (rows[0].Id, rows[0].Tenant, rows[0].Database);
            if (!database.StartsWith("erp_e_", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A copy's database is named erp_e_…; this row names another, so nothing is dropped.");
            }

            cluster = await TenantProvisioner.ReadClusterAsync(cp, tx, rows[0].Cluster, cancellationToken).ConfigureAwait(false);
            await RetireRowAsync(cp, tx, actor, databaseId, cancellationToken).ConfigureAwait(false);
            await Sql.ExecuteAsync(cp, tx, "update cp.support_grants set status = 'revoked', revoked_at = $2, revoked_by = 'platform:retired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where tenant_database_id = $1 and status in ('requested', 'approved')", cancellationToken,
                databaseId, clock.UtcNow, actor.Id).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(cp, tx, clock, actor, "tenant.environment.retire", tenantId, new { code = customer, environment = env, database, reason = reason.Trim() }, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await DropAsync(cluster, database, cancellationToken).ConfigureAwait(false);
        await DropLoginsAsync(cluster, customer, env, cancellationToken).ConfigureAwait(false);
        await RemoveStorageAsync(customer, env, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The folders of the file store and the secret store that belong to one copy and to nobody else: its runtime code is the customer's code, a dash and the kind of copy, and a customer's code
    /// never holds a dash (<see cref="TenantCodes.Validate"/>), so the name can never be a customer's. Anything that is not a copy is refused.
    /// </summary>
    internal static (string Files, string Keys, string Logins) StorageOf(string customer, string env)
    {
        TenantCodes.Validate(customer);
        if (!EnvironmentTypes.Copies.Contains(env, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Only the files and secrets of a UAT or sandbox copy are ever removed.");
        }

        var runtime = EnvironmentCodes.Of(customer, env);
        return ($"tenants/{runtime}/", $"tenants/{runtime}/", $"tenant/{runtime}/");
    }

    /// <summary>The copy's files and its secrets: field and file keys, the passwords of its logins, and whatever its testers stored there.</summary>
    private async Task RemoveStorageAsync(string customer, string env, CancellationToken ct)
    {
        var (filesFolder, keys, logins) = StorageOf(customer, env);
        if (files is not null)
        {
            await files.DeleteFolderAsync(filesFolder, ct).ConfigureAwait(false);
        }

        await secrets.RemoveFolderAsync(keys, ct).ConfigureAwait(false);
        await secrets.RemoveFolderAsync(logins, ct).ConfigureAwait(false);
    }

    private async Task DropLoginsAsync(ClusterInfo cluster, string customer, string env, CancellationToken ct)
    {
        await using var server = await new ClusterAdministrator(secrets).OpenServerAsync(cluster, ct).ConfigureAwait(false);
        foreach (var (kind, _) in TenantLogins.All)
        {
            await ClusterAdministrator.DropLoginAsync(server, cluster.Name, TenantLogins.EnvironmentLoginName(customer, env, kind), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The sandbox expiry run (<c>cp.sandbox_expiry</c>): every sandbox past its date (injected clock) is retired, in the name of the platform person who made it
    /// (the audit says "sandbox expired"). Returns the codes retired.
    /// </summary>
    public async Task<IReadOnlyList<string>> ExpireAsync(CancellationToken cancellationToken)
    {
        List<(string Code, Guid By)> due;
        await using (var cp = await OpenControlPlaneAsync(cancellationToken).ConfigureAwait(false))
        {
            due = [.. await ReadAsync(cp, null, """
                select t.code || '-' || d.env_type, d.created_by from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
                where d.env_type = 'sandbox' and d.status in ('creating', 'ready', 'migrating', 'maintenance') and d.expires_at <= $1 order by 1
                """, r => (r.GetString(0), r.GetGuid(1)), cancellationToken, clock.UtcNow).ConfigureAwait(false)];
        }

        var retired = new List<string>();
        foreach (var (code, by) in due)
        {
            try
            {
                await RetireAsync(new PlatformActor(by, string.Empty, "expiry"), code, "sandbox expired", cancellationToken).ConfigureAwait(false);
                retired.Add(code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Review L9: one sandbox that cannot be retired now (another host retiring it, a busy database) does not stop the others; the next run tries again.
            }
        }

        return retired;
    }

    /// <summary>Every database of one customer (or of all), production and copies, retired copies last.</summary>
    public async Task<IReadOnlyList<EnvironmentRow>> ListAsync(string? customerCode, CancellationToken cancellationToken)
    {
        await using var cp = await OpenControlPlaneAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(cp, null, """
            select case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end, t.code, d.env_type, d.status, d.database_name,
                   coalesce((select array_agg(h.host order by h.host) from cp.tenant_domains h
                             where h.tenant_id = t.id and (h.tenant_database_id = d.id or (h.tenant_database_id is null and d.env_type = 'production'))), '{}'),
                   d.source_taken_at, d.masked_at, d.masking_profile_version, d.expires_at, coalesce(jsonb_array_length(d.outbound_allowlist), 0), d.created_at
            from cp.tenant_databases d join cp.tenants t on t.id = d.tenant_id
            where ($1::text is null or t.code = $1)
            order by t.code, d.status = 'retired', d.env_type, d.created_at desc
            limit 500
            """, r => new EnvironmentRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<string[]>(5),
                r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetString(8),
                r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.GetInt32(10), r.GetFieldValue<DateTimeOffset>(11)),
            cancellationToken, customerCode?.Trim().ToLowerInvariant()).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task StepAsync(PlatformActor actor, Plan plan, string step, IProvisioningProgress? progress, CancellationToken ct)
    {
        await plan.Claim.CheckAsync(ct).ConfigureAwait(false);
        await using (var cp = await OpenControlPlaneAsync(ct).ConfigureAwait(false))
        {
            await PlatformAudit.WriteAsync(cp, null, clock, actor, "tenant.environment.create." + step, plan.TenantId, new { code = plan.CustomerCode, environment = plan.EnvType }, ct).ConfigureAwait(false);
        }

        if (progress is not null)
        {
            await progress.StepCompletedAsync(step, ct).ConfigureAwait(false);
        }
    }

    private async Task DropAsync(ClusterInfo cluster, string database, CancellationToken ct)
    {
        if (!database.StartsWith("erp_e_", StringComparison.Ordinal))
        {
            return; // never anything but a copy's database
        }

        await using var server = await new ClusterAdministrator(secrets).OpenServerAsync(cluster, ct).ConfigureAwait(false);
        await Sql.ExecuteAsync(server, null, $"drop database if exists {Sql.Identifier(database)} with (force)", ct).ConfigureAwait(false);
    }

    private async Task<NpgsqlConnection> OpenAsync(ClusterInfo cluster, string database, string appSecretRef, CancellationToken ct)
    {
        var credential = DatabaseCredential.Parse(await secrets.GetAsync(TenantLogins.SecretRef(appSecretRef, TenantLogins.Owner), ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The copy's owner login has no stored credential."));
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = cluster.Host, Port = cluster.Port, Database = database, Username = credential.Username, Password = credential.Password, Pooling = false, ApplicationName = "erp-environment",
        }.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private async Task<NpgsqlConnection> OpenControlPlaneAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static async Task<List<T>> ReadAsync<T>(NpgsqlConnection c, NpgsqlTransaction? tx, string sql, Func<NpgsqlDataReader, T> map, CancellationToken ct, params object?[] values)
    {
        var list = new List<T>();
        await using var command = Sql.Command(c, tx, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(map(reader));
        }

        return list;
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // the file was not written, or is gone
        }
    }
}
