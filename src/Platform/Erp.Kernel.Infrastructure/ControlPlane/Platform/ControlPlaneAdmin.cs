using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Platform;

/// <summary>
/// Set-up of the control-plane database (S1.03 build item 1): migrations, the first platform admin, the module catalogue,
/// database clusters and public signing keys. Every write is idempotent and keyed by a stable code.
/// </summary>
public sealed class ControlPlaneAdmin(ControlPlaneOptions options, ISecretStore secrets, IClock clock)
{
    /// <summary>Modules the platform knows (mirrors module manifests). Display names here are operator-facing only.</summary>
    /// <summary>
    /// The modules of this product with the D-24 feature keys each unlocks (slice S1.09b: from the entitlement key catalogue;
    /// the kernel's key is platform.base). <c>migrate</c> brings cp.module_catalog in step.
    /// </summary>
    public static readonly IReadOnlyList<(string ModuleId, string Name, string Kind, string[] EntitlementKeys)> Modules =
    [
        ("kernel", "Platform kernel", "kernel", [.. Erp.Kernel.Infrastructure.Entitlements.EntitlementCatalogs.Keys.KeysOf("kernel")]),
        ("hrm", "Human resources (HRMIS)", "business", [.. Erp.Kernel.Infrastructure.Entitlements.EntitlementCatalogs.Keys.KeysOf("hrm")]),
    ];

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <summary>
    /// Applies the pending control-plane scripts and records each with its checksum in cp.schema_history (CR-006, slice
    /// S1.11f2; a recorded script that changed stops the run), closes the database to logins that were not granted
    /// access, and seeds the first platform admin and the module catalogue. <paramref name="migrated"/> receives the
    /// migration counts.
    /// </summary>
    /// <remarks>
    /// G31 (R-3471, line A36): <paramref name="second"/> is the second platform admin of an installation. The console holds every new admin and licensing person for a second
    /// admin, so an installation needs two from the start, two different people. The second is made only while fewer than two admins are active: later admins are added on
    /// the console, and a person who left does not come back because the settings still name them.
    /// </remarks>
    public async Task<PlatformActor> BootstrapAsync(MigrationSet migrations, string adminEmail, string adminName, CancellationToken cancellationToken, Action<SchemaMigrationResult>? migrated = null,
        (string Email, string Name)? second = null)
    {
        if (second is { } other)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(other.Email);
            ArgumentException.ThrowIfNullOrWhiteSpace(other.Name);
            if (string.Equals(other.Email.Trim(), adminEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The two platform administrators are the same person; name two different people (nobody approves their own request).");
            }

            if (!PlatformConsole.PlatformEmails.IsValid(other.Email.Trim().ToLowerInvariant()))
            {
                throw new ArgumentException("The second platform administrator's e-mail is not a valid address.");
            }
        }

        ArgumentNullException.ThrowIfNull(migrations);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminEmail);
        ArgumentException.ThrowIfNullOrWhiteSpace(adminName);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var result = await ControlPlaneSchemaMigrator.ApplyAsync(connection, migrations.ControlPlaneScripts, clock, BaselineSeed.SystemUserId, cancellationToken).ConfigureAwait(false);
        migrated?.Invoke(result);
        await Sql.ExecuteAsync(connection, null,
            "do $do$ begin execute format('revoke connect on database %I from public', current_database()); end $do$", cancellationToken).ConfigureAwait(false);
        await EnsureApiRoleAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureConsoleRoleAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureWorkerRoleAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureExactRoleAsync(connection, RelayRole, RelayGrants, cancellationToken).ConfigureAwait(false); // S1.77a

        var email = adminEmail.Trim().ToLowerInvariant();
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        await Sql.ExecuteAsync(connection, null, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            select $1, $2, $3, 'platform_admin', false, 'active', $4, $1, $4, $1
            where not exists (select 1 from cp.platform_users where email = $2 and not is_deleted)
            """, cancellationToken, id, email, adminName.Trim(), now).ConfigureAwait(false);
        var actor = await FindActorAsync(connection, email, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Platform user {email} exists but is disabled.");
        if (second is { } colleague)
        {
            await EnsureSecondAdminAsync(connection, actor, colleague.Email.Trim().ToLowerInvariant(), colleague.Name.Trim(), cancellationToken).ConfigureAwait(false);
        }

        foreach (var (moduleId, name, kind, keys) in Modules)
        {
            var inserted = await Sql.ExecuteAsync(connection, null, """
                insert into cp.module_catalog (id, module_id, name, kind, entitlement_keys, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $6, $7) on conflict (module_id) do nothing
                """, cancellationToken, Guid.CreateVersion7(now), moduleId, name, kind, keys, now, actor.Id).ConfigureAwait(false);
            if (inserted > 0)
            {
                await PlatformAudit.WriteAsync(connection, null, clock, actor, "module_catalog.add", null, new { module_id = moduleId }, cancellationToken).ConfigureAwait(false);
            }
            else if (await Sql.ExecuteAsync(connection, null, """
                update cp.module_catalog set entitlement_keys = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1
                where module_id = $1 and entitlement_keys is distinct from $2
                """, cancellationToken, moduleId, keys, now, actor.Id).ConfigureAwait(false) > 0)
            {
                // Slice S1.09b: the keys follow the entitlement key catalogue (D-24); earlier releases stored "hrm".
                await PlatformAudit.WriteAsync(connection, null, clock, actor, "module_catalog.keys", null, new { module_id = moduleId, entitlement_keys = keys }, cancellationToken).ConfigureAwait(false);
            }
        }

        return actor;
    }

    /// <summary>
    /// Makes the second platform admin (see <see cref="BootstrapAsync"/>), as the first one is made: not yet able to sign in, their link comes from <c>platform admin-link</c>.
    /// The audit row has an action of its own: the first admin did not create this account, so neither is barred from approving the other's requests.
    /// </summary>
    private async Task EnsureSecondAdminAsync(NpgsqlConnection connection, PlatformActor first, string email, string name, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        var made = await Sql.ExecuteAsync(connection, transaction, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            select $1, $2, $3, 'platform_admin', false, 'active', $4, $1, $4, $1
            where not exists (select 1 from cp.platform_users where email = $2 and not is_deleted)
              and (select count(*) from cp.platform_users where role = 'platform_admin' and status = 'active' and not is_deleted) < 2
            """, cancellationToken, id, email, name, now).ConfigureAwait(false);
        if (made > 0)
        {
            await PlatformAudit.WriteAsync(connection, transaction, clock, first, "platform.setup.second_admin", null, new { made = id, email }, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The platform admins who may sign in or still can activate; an installation with fewer than two cannot approve anything (G31).</summary>
    public async Task<IReadOnlyList<string>> ActiveAdminsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Sql.Command(connection, null, "select email from cp.platform_users where role = 'platform_admin' and status = 'active' and not is_deleted order by created_at, id", []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<string>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    /// <summary>Group role (no login) of the API hosts' control-plane login: read access to what the API reads, nothing else.</summary>
    public const string ApiRole = "cp_api";

    /// <summary>The control-plane tables the API host reads (tenant resolution, licence and usage pages); it writes none.</summary>
    public static readonly IReadOnlyList<string> ApiTables =
        ["cp.tenants", "cp.tenant_domains", "cp.tenant_databases", "cp.db_clusters", "cp.entitlements", "cp.tenant_module_versions", "cp.usage_meters",
            "cp.pack_catalog", "cp.signing_keys", // S1.23b: the pack manager lists the catalogue and checks signatures again
            "cp.licence_revocations", // S1.74a-r1 (R-1259): the tenant lookup reads whether the licence in force is revoked
            "cp.tenant_moves", // S1.74a-r1 (R-1252): the console lists a customer's moves
            "cp.tenant_pack_versions"]; // S1.74b (R-1512): the pack catalogue view shows which customers run which pack versions

    /// <summary>
    /// Slice S1.17a (ruling Q1: the console runs in the API host): the platform tables the API host's sign-in and user
    /// administration write. Rows are added and updated, never deleted, except a pending authenticator and a credential
    /// removed by a sign-in reset. cp.platform_audit takes inserts only (its trigger refuses changes anyway).
    /// </summary>
    public static readonly IReadOnlyList<(string Table, string Privileges)> ApiPlatformGrants =
    [
        ("cp.platform_users", "select, insert, update"),
        ("cp.platform_credentials", "select, insert, update, delete"),
        ("cp.platform_mfa_devices", "select, insert, update, delete"),
        ("cp.platform_sessions", "select, insert, update"),
        ("cp.platform_tokens", "select, insert, update, delete"), // delete: used or expired tokens older than a day (review finding 9)
        ("cp.platform_audit", "select, insert"),
        ("cp.platform_requests", "select, insert, update"), // S1.17b: held requests of the console
        ("cp.platform_saved_views", "select, insert, update, delete"), // S1.17b: a person's own customer-list filters
        ("cp.fleet_runs", "select"), // S1.63a: the fleet dashboard reads with the sign-in login; the console login writes
        ("cp.fleet_run_tenants", "select"),
        ("cp.audit_anchors", "select (tenant_id, day, last_hash)"), // G31: the check of a customer's change history compares its daily anchors with the vendor's copies
        ("cp.masking_profiles", "select"), // S1.63b: the environments page reads the profiles and reports
        ("cp.support_grants", "select, insert, update"), // S1.63b (R-760): support grants are asked, decided, used and revoked through the API host
        // S1.77a (R-778): the console's push relay page reads the relay's records and blocks, unblocks, revokes and raises limits; it never sends or deletes.
        ("cp.push_relay_licences", "select, update (status, blocked_at, blocked_by, block_reason, rate_per_minute, rate_per_day, updated_at, updated_by, row_version)"),
        ("cp.push_relay_installations", "select, update (revoked_at, revoked_by, revoke_reason, updated_at, updated_by, row_version)"),
        ("cp.push_relay_usage", "select"),
        ("cp.push_relay_deliveries", "select"),
        ("cp.push_relay_windows", "select, insert, update (closed_at, closed_by, updated_at, updated_by, row_version)"), // review S1.77 H1
        // G19 (R-3374): a customer who leaves says on their own page that the copy was received or declined; closing and deleting are written with the console login.
        ("cp.tenant_offboardings", "select, update (copy_state, copy_stated_via, copy_stated_by, copy_statement, copy_stated_at, copy_export_id, copy_manifest_sha256, updated_at, updated_by, row_version)"),
        ("cp.tenant_moves", "select"), // G19 (R-3379): the pages of a move and of a customer who leaves
    ];

    /// <summary>
    /// Slice S1.17b (R-099): the second control-plane login of the console. Group role (no login) for the customer actions the console runs in the
    /// API host: creating a customer, applying an entitlement, suspend, resume, legal hold and backup records. Never delete, except the host names of a retired UAT or sandbox copy (S1.63b, R-754); the audit takes inserts only.
    /// The operator gives the API host a login that is a member of it (<c>ConnectionStrings:ControlPlaneConsole</c>, docs/runbooks/platform-console.md).
    /// </summary>
    public const string ConsoleRole = "cp_console";

    public static readonly IReadOnlyList<(string Table, string Privileges)> ConsoleGrants =
    [
        ("cp.tenants", "select, insert, update"),
        // S1.63b (R-754): delete only to remove the host names of a retired UAT or sandbox copy; production's hosts are never deleted by the product.
        ("cp.tenant_domains", "select, insert, update, delete"),
        ("cp.tenant_databases", "select, insert, update"),
        ("cp.tenant_module_versions", "select, insert, update"),
        ("cp.entitlements", "select, insert, update"),
        ("cp.license_events", "select, insert"),
        ("cp.usage_meters", "select, insert, update"),
        ("cp.db_clusters", "select"),
        ("cp.signing_keys", "select"),
        ("cp.module_catalog", "select"),
        ("cp.pack_catalog", "select"),
        ("cp.audit_anchors", "select"),
        ("cp.platform_users", "select"),
        ("cp.platform_audit", "select, insert"),
        ("cp.fleet_runs", "select, insert, update"), // S1.63a (R-670): fleet runs execute in the console's background
        ("cp.fleet_run_tenants", "select, insert, update"),
        ("cp.masking_profiles", "select, insert"), // S1.63b (R-755): the shipped profiles are recorded when a copy is made
        ("cp.support_grants", "select, update"), // S1.63b: retiring a copy ends its support grants
        // S1.74a-r1 (R-1259): a revoked licence is refused at apply and upload; S1.74a2 (R-1378): on premises the consented online step applies the vendor's signed list
        ("cp.licence_revocations", "select, insert"),
        ("cp.tenant_pack_versions", "select, insert, update, delete"), // S1.74b (R-1512): the tenant report records the packs each customer database runs; a pack taken out has its row removed
        // G19 (R-3372): the closing, the deletion with its progress and certificate; a request is carried out, ended by a legal hold or by a customer who stays, never asked or decided with this login.
        ("cp.tenant_offboardings", "select, insert, update"),
        ("cp.platform_requests", "select, update (status, applied_by, applied_at, result, updated_at, updated_by, row_version)"),
        ("cp.tenant_moves", "select, insert, update"), // G19 (R-3379): a move started on the console
    ];

    /// <summary>
    /// R-578 (review S1.53b finding 8): group role (no login) of the worker host's control-plane login (<c>ERP_CONTROL_PLANE</c> of the worker).
    /// The operator gives the worker a login that is a member of it (docs/runbooks/tenant-operations.md); the migrator keeps the owner login.
    /// </summary>
    public const string WorkerRole = "cp_worker";

    /// <summary>
    /// R-578: exactly what the worker host's jobs do on the control plane, read from every statement it can reach: the customer list and
    /// directory (<c>ServedTenants</c>, <c>TenantDirectory</c>, <c>TenantHosts</c>, the licence resolver and its signature check), the
    /// licence refresh (<c>LicenceMaintenance</c>: the state of an entitlement, licence events, usage readings, limit-event copies), the audit
    /// anchors (<c>AnchorPublisher</c>, <c>AuditAnchorCopies</c>, the acting platform user and the platform audit row). Column lists keep
    /// the writes to the state and reading columns: the worker can never change an entitlement's claims, dates or signature, insert one, or
    /// read more of a platform user than names the actor. No delete anywhere; every table not listed stays closed.
    /// </summary>
    public static readonly IReadOnlyList<(string Table, string Privileges)> WorkerGrants =
    [
        ("cp.tenants", "select, update (licence_time_seen)"), // S1.74a-r1 (R-1256): the licence refresh moves the clock high-water mark forward
        ("cp.tenant_domains", "select"),
        ("cp.tenant_databases", "select"),
        ("cp.db_clusters", "select"),
        ("cp.tenant_module_versions", "select"),
        ("cp.signing_keys", "select"),
        ("cp.entitlements", "select, update (status, state_since, updated_at, updated_by, row_version)"),
        ("cp.licence_revocations", "select"), // S1.74a-r1 (R-1259): a revoked licence in force gives read-only use
        ("cp.license_events", "select, insert"),
        ("cp.usage_meters", "select, insert, update (value, as_of, updated_at, updated_by, row_version)"),
        ("cp.audit_anchors", "select, insert"),
        ("cp.platform_users", "select (id, email, role, status, is_deleted)"),
        ("cp.platform_audit", "insert"),
    ];

    /// <summary>
    /// S1.77a (R-771, R-780): group role (no login) of the push relay's own control-plane login (<c>ConnectionStrings:ControlPlaneRelay</c>), so a fault in
    /// the relay reaches nothing else of the control plane: its five tables, the entitlement signing keys (to check a licence), the code and kind of a
    /// registered customer (a SaaS customer never uses the relay) and the version, add-on and end of the vendor's own record of its entitlement (review M1), the
    /// registration windows the console opened (review H1) and inserts into the platform audit. Delete only where the purge needs it. Rebuilt exactly
    /// on every <c>migrate</c>, like the worker's role.
    /// </summary>
    public const string RelayRole = "cp_relay";

    public static readonly IReadOnlyList<(string Table, string Privileges)> RelayGrants =
    [
        ("cp.push_relay_licences", "select, insert, update (licence_version, mobile_apps, licence_ends_on, licence_checked_at, licence_key_id, last_refusal_code, last_refusal_at, updated_at, row_version)"),
        ("cp.push_relay_installations", "select, insert, update (retires_at, last_used_at, updated_at, row_version)"),
        ("cp.push_relay_nonces", "select, insert, delete"),
        ("cp.push_relay_usage", "select, insert, update (sent, refused, updated_at, row_version), delete"),
        ("cp.push_relay_deliveries", "select, insert, update (outcome_code, attempts, sent_at, updated_at, row_version), delete"),
        ("cp.push_relay_windows", "select, update (used_at, used_key_id, updated_at, row_version)"), // review S1.77 H1: a window admits one key
        ("cp.signing_keys", "select (key_id, purpose, public_key, valid_from, valid_to, revoked_at)"),
        ("cp.tenants", "select (id, code, deployment_type)"),
        // review S1.77 M1: the vendor's own record of the customer's licence; S1.74a2 (R-1378, FR-KRN-ENT-11): the whole signed file, for online activation
        ("cp.entitlements", "select (tenant_id, version, edition, claims, signature, signing_key_id, effective_from, expires_at, status, licence_id)"),
        ("cp.usage_meters", "select, insert, update (value, as_of, updated_at, updated_by, row_version)"), // S1.74a2 (R-1378): an installation's consented usage report
        ("cp.licence_revocations", "select (licence_id)"), // S1.74a-r1 (R-1259): a revoked licence registers nothing
        ("cp.platform_audit", "insert"),
    ];

    /// <summary>
    /// S1.03 review finding 11: the API host need not use the migrator's login. <see cref="ApiRole"/> may connect and read
    /// <see cref="ApiTables"/> only; the operator gives the API a login that is a member of it (docs/runbooks/tenant-operations.md).
    /// The role is created only when the migrating login may create roles; otherwise the runbook's statements are run once.
    /// </summary>
    private static async Task EnsureApiRoleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (await Sql.ScalarAsync<bool>(connection, null, "select rolsuper or rolcreaterole from pg_roles where rolname = current_user", cancellationToken).ConfigureAwait(false))
        {
            await Provisioning.ClusterAdministrator.EnsureNoLoginRolesAsync(connection, [ApiRole], cancellationToken).ConfigureAwait(false);
        }

        if (!await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_roles where rolname = $1)", cancellationToken, ApiRole).ConfigureAwait(false))
        {
            return;
        }

        // Constant names only (ApiRole, ApiTables); nothing from input.
        await Sql.ExecuteAsync(connection, null,
            $"do $do$ begin execute format('grant connect on database %I to {ApiRole}', current_database()); end $do$", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, null, $"grant usage on schema cp to {ApiRole}", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, null, $"grant select on {string.Join(", ", ApiTables)} to {ApiRole}", cancellationToken).ConfigureAwait(false);
        foreach (var (table, privileges) in ApiPlatformGrants)
        {
            await Sql.ExecuteAsync(connection, null, $"grant {privileges} on {table} to {ApiRole}", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task EnsureConsoleRoleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (await Sql.ScalarAsync<bool>(connection, null, "select rolsuper or rolcreaterole from pg_roles where rolname = current_user", cancellationToken).ConfigureAwait(false))
        {
            await Provisioning.ClusterAdministrator.EnsureNoLoginRolesAsync(connection, [ConsoleRole], cancellationToken).ConfigureAwait(false);
        }

        if (!await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_roles where rolname = $1)", cancellationToken, ConsoleRole).ConfigureAwait(false))
        {
            return;
        }

        // Constant names only (ConsoleRole, ConsoleGrants); nothing from input.
        await Sql.ExecuteAsync(connection, null,
            $"do $do$ begin execute format('grant connect on database %I to {ConsoleRole}', current_database()); end $do$", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, null, $"grant usage on schema cp to {ConsoleRole}", cancellationToken).ConfigureAwait(false);
        foreach (var (table, privileges) in ConsoleGrants)
        {
            await Sql.ExecuteAsync(connection, null, $"grant {privileges} on {table} to {ConsoleRole}", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// R-578: creates <see cref="WorkerRole"/> when the migrating login may create roles, then makes its rights exactly
    /// <see cref="WorkerGrants"/>: in one transaction every right of the role on the control-plane schema is taken away and the list is
    /// granted again, so a right added by hand does not survive the next <c>migrate</c> and the worker never sees a moment without its rights.
    /// </summary>
    private static async Task EnsureWorkerRoleAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (await Sql.ScalarAsync<bool>(connection, null, "select rolsuper or rolcreaterole from pg_roles where rolname = current_user", cancellationToken).ConfigureAwait(false))
        {
            await Provisioning.ClusterAdministrator.EnsureNoLoginRolesAsync(connection, [WorkerRole], cancellationToken).ConfigureAwait(false);
        }

        if (!await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_roles where rolname = $1)", cancellationToken, WorkerRole).ConfigureAwait(false))
        {
            return;
        }

        // Constant names only (WorkerRole, WorkerGrants); nothing from input. Revoking a table's rights also revokes its column rights.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"revoke all on all tables in schema cp from {WorkerRole}", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"revoke all on all sequences in schema cp from {WorkerRole}", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction,
            $"do $do$ begin execute format('grant connect on database %I to {WorkerRole}', current_database()); end $do$", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"grant usage on schema cp to {WorkerRole}", cancellationToken).ConfigureAwait(false);
        foreach (var (table, privileges) in WorkerGrants)
        {
            await Sql.ExecuteAsync(connection, transaction, $"grant {privileges} on {table} to {WorkerRole}", cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// S1.77a: creates a group role when the migrating login may create roles, then makes its rights on the control-plane schema exactly
    /// <paramref name="grants"/> in one transaction (the pattern of <see cref="EnsureWorkerRoleAsync"/>): a right added by hand does not survive <c>migrate</c>.
    /// </summary>
    private static async Task EnsureExactRoleAsync(NpgsqlConnection connection, string role, IReadOnlyList<(string Table, string Privileges)> grants, CancellationToken cancellationToken)
    {
        if (await Sql.ScalarAsync<bool>(connection, null, "select rolsuper or rolcreaterole from pg_roles where rolname = current_user", cancellationToken).ConfigureAwait(false))
        {
            await Provisioning.ClusterAdministrator.EnsureNoLoginRolesAsync(connection, [role], cancellationToken).ConfigureAwait(false);
        }

        if (!await Sql.ScalarAsync<bool>(connection, null, "select exists (select 1 from pg_roles where rolname = $1)", cancellationToken, role).ConfigureAwait(false))
        {
            return;
        }

        // Constant names only (RelayRole, RelayGrants); nothing from input. Revoking a table's rights also revokes its column rights.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"revoke all on all tables in schema cp from {role}", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"revoke all on all sequences in schema cp from {role}", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction,
            $"do $do$ begin execute format('grant connect on database %I to {role}', current_database()); end $do$", cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, transaction, $"grant usage on schema cp to {role}", cancellationToken).ConfigureAwait(false);
        foreach (var (table, privileges) in grants)
        {
            await Sql.ExecuteAsync(connection, transaction, $"grant {privileges} on {table} to {role}", cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The active platform user an operator command runs as.</summary>
    public async Task<PlatformActor> ActorAsync(string email, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await FindActorAsync(connection, email.Trim().ToLowerInvariant(), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{email} is not an active platform user.");
    }

    private static async Task<PlatformActor?> FindActorAsync(NpgsqlConnection connection, string email, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, null,
            "select id, email, role from cp.platform_users where email = $1 and not is_deleted and status = 'active'", [email]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new PlatformActor(reader.GetGuid(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    /// <summary>
    /// Registers (or updates) a PostgreSQL server for customer databases. The administrator credential goes to the secret
    /// store; the table keeps only its reference (KRN-TEN-02). The address of a server that already holds customer
    /// databases changes only with <paramref name="allowAddressChange"/>: it moves every customer on it (S1.03 review finding 6).
    /// </summary>
    public async Task<Guid> AddClusterAsync(PlatformActor actor, string name, string regionCode, string host, int port, int maxDatabases, DatabaseCredential admin, CancellationToken cancellationToken, bool allowAddressChange = false)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(admin);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var check = Sql.Command(connection, transaction, """
            select c.host, c.port, (select count(*) from cp.tenant_databases d where d.db_cluster_id = c.id and d.status <> 'retired')
            from cp.db_clusters c where c.name = $1 for update
            """, [name]))
        await using (var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                && (reader.GetString(0) != host || reader.GetInt32(1) != port) && reader.GetInt64(2) > 0 && !allowAddressChange)
            {
                throw new InvalidOperationException(
                    $"Cluster {name} holds {reader.GetInt64(2)} customer database(s) at {reader.GetString(0)}:{reader.GetInt32(1)}. Changing its address to {host}:{port} " +
                    "moves all of them; do it only after they have been moved, and repeat with --change-address yes. API hosts must then be restarted.");
            }
        }

        // The secret is written only once the change is known to be allowed; the reference never points at nothing.
        var secretRef = "cluster/" + name + "/admin";
        await secrets.PutAsync(secretRef, admin.ToSecret(), cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var id = await Sql.ScalarAsync<Guid>(connection, transaction, """
            insert into cp.db_clusters (id, name, region_code, host, port, max_databases, admin_secret_ref, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, $7, 'active', $8, $9, $8, $9)
            on conflict (name) do update set region_code = excluded.region_code, host = excluded.host, port = excluded.port,
                max_databases = excluded.max_databases, admin_secret_ref = excluded.admin_secret_ref,
                updated_at = excluded.updated_at, updated_by = excluded.updated_by, row_version = cp.db_clusters.row_version + 1
            returning id
            """, cancellationToken, Guid.CreateVersion7(now), name, regionCode, host, port, maxDatabases, secretRef, now, actor.Id).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, transaction, clock, actor, "cluster.register", null, new { name, region_code = regionCode, host, port, max_databases = maxDatabases }, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    /// <summary>Registers a public signing key (cp.signing_keys); a key id that already exists keeps its key.</summary>
    public async Task AddSigningKeyAsync(PlatformActor actor, string keyId, string purpose, byte[] subjectPublicKeyInfo, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        var inserted = await Sql.ExecuteAsync(connection, transaction, """
            insert into cp.signing_keys (id, key_id, purpose, public_key, valid_from, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $5, $6, $5, $6) on conflict (key_id) do nothing
            """, cancellationToken, Guid.CreateVersion7(now), keyId, purpose, subjectPublicKeyInfo, now, actor.Id).ConfigureAwait(false);
        if (inserted > 0)
        {
            await PlatformAudit.WriteAsync(connection, transaction, clock, actor, "signing_key.add", null, new { key_id = keyId, purpose }, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
