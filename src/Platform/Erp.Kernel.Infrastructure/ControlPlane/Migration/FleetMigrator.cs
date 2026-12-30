using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Migration;

/// <summary>Outcome for one customer database.</summary>
public sealed record TenantMigrationOutcome(string Code, bool Succeeded, int Applied, string? SchemaVersion, string? Error)
{
    /// <summary>Problems found but not repaired, for example the protected Tenant Admin role missing a mandatory permission (CR-024).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Permissions taken from untouched baseline roles that no longer include them (S1.81c, R-1928).</summary>
    public int GrantsRevoked { get; init; }

    /// <summary>The customer's own roles that hold a permission the shipped role excludes or one reserved to other roles: for its administrator to review (R-1928).</summary>
    public IReadOnlyList<string> RolesHoldingExcluded { get; init; } = [];

    /// <summary>The customer's edited or copied roles that lack a permission the shipped role gained (R-3261), as "code lacks a, b" lines.</summary>
    public IReadOnlyList<string> RolesLackingAnnounced { get; init; } = [];

    /// <summary>Companies where a switch a new right of a shipped role leans on is off (R-3611).</summary>
    public IReadOnlyList<string> SwitchesOff { get; init; } = [];

    /// <summary>Report schedules and file exchanges that sent names, which are personal now, so their files leave them out (R-3902).</summary>
    public IReadOnlyList<string> SendingNames { get; init; } = [];

    /// <summary>The customer has several companies, and every tenant administrator is one of a single company (S1.94, R-2981): a platform Super Admin gives somebody the role for all with <c>tenant admin-grant</c>.</summary>
    public bool NoAdministratorOfAllCompanies { get; init; }

    /// <summary>Accounts still open whose last day is over, and whether every tenant administrator is among them (S1.94b, R-3110).</summary>
    public IReadOnlyList<string> AccountsPastTheirLastDay { get; init; } = [];

    public bool AllAdministratorsEnded { get; init; }

    /// <summary>No active tenant administrator is without an end date (R-3182).</summary>
    public bool NoAdministratorStays { get; init; }

    /// <summary>What the upgrade did about the box "needs an authenticator app" (G28, R-3453).</summary>
    public Access.AuthenticatorUpgrade? Authenticator { get; init; }

    /// <summary>Shipped import templates the customer changed that do not read a column of their import type: its values are left out of a file, so its administrator decides (review S1.87 M2).</summary>
    public IReadOnlyList<string> ImportTemplatesLeavingOut { get; init; } = [];

    /// <summary>Shipped document texts and choice-list entries the customer changed, so that this release left them alone, each with what it lacks (G9, R-3308).</summary>
    public IReadOnlyList<string> DocumentTemplatesKept { get; init; } = [];

    public IReadOnlyList<string> ChoicesKept { get; init; } = [];

    /// <summary>Slice S1.63a (R-675): the kind of failure (<see cref="MigrationFailure"/>).</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Slice S1.63a (R-675): file, SQLSTATE and constraint only; never the database's message.</summary>
    public string? ErrorText { get; init; }
}

/// <summary>
/// The migrator command (S1.03 build item 5): applies pending migrations to every customer database one at a time.
/// A failure puts that customer's database in <c>maintenance</c> (no requests are served for it), is recorded in
/// cp.platform_audit, and the migrator continues with the next customer. A database in maintenance is retried on
/// the next run. Canary batches are the fleet run of slice S1.63a (FR-KRN-TEN-11), which calls <see cref="MigrateOneAsync"/> per tenant. Before anything is changed, every stored entitlement must
/// still pass this release's key catalogue (S1.09b review finding 2); otherwise the run stops and names the customers.
/// </summary>
public sealed class FleetMigrator(ControlPlaneOptions options, ISecretStore secrets, IClock clock, MigrationSet migrations)
{
    public async Task<IReadOnlyList<TenantMigrationOutcome>> MigrateAsync(PlatformActor actor, string? onlyTenantCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);

        await EnsureEntitlementsReadableAsync(onlyTenantCode, cancellationToken).ConfigureAwait(false);
        var outcomes = new List<TenantMigrationOutcome>();
        foreach (var tenant in await TenantsAsync(onlyTenantCode, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcomes.Add(await MigrateOneAsync(actor, tenant, "migrate", cancellationToken).ConfigureAwait(false));
        }

        return outcomes;
    }

    /// <summary>
    /// One customer database: pending migrations and the module set-up steps, its versions recorded, back to <c>ready</c> (maintenance cleared).
    /// On a failure the database goes into <c>maintenance</c> with <paramref name="maintenanceSource"/> and the error code as its reason, and the
    /// platform audit records the file, SQLSTATE and constraint only (slice S1.63a, R-675). A fleet run (S1.63a) calls this per tenant; the
    /// stored-entitlement check is the caller's (<see cref="EnsureEntitlementsReadableAsync"/>).
    /// </summary>
    public async Task<TenantMigrationOutcome> MigrateOneAsync(PlatformActor actor, ResolvedTenant tenant, string maintenanceSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(tenant);
        // S1.74a-r1 (FR-KRN-ENT-09, R-1258): the second line of the maintenance block; nothing is changed and the installed version keeps working.
        var maintenance = await Releases.ReleaseMaintenance.CheckAsync(options, tenant, Erp.Kernel.Domain.Entitlements.LicenceStates.Today(clock.UtcNow, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(null)),
            cancellationToken).ConfigureAwait(false);
        if (maintenance.Blocked)
        {
            await AuditAsync(actor, "tenant.migrate", tenant, new { code = tenant.Code, refused = Releases.ReleaseMaintenance.Refusal, maintenance_expires_at = maintenance.MaintenanceExpiresAt, release = maintenance.ReleaseVersion }, cancellationToken).ConfigureAwait(false);
            return new TenantMigrationOutcome(tenant.Code, false, 0, null, maintenance.Unverified
                ? $"{Releases.ReleaseMaintenance.Refusal}: the stored licence does not verify, so its maintenance date is not taken; nothing was changed"
                : $"{Releases.ReleaseMaintenance.Refusal}: maintenance ended {maintenance.MaintenanceExpiresAt:yyyy-MM-dd}, before release {maintenance.ReleaseVersion} of {maintenance.ReleasedOn:yyyy-MM-dd}; nothing was changed");
        }

        var provisioner = new TenantProvisioner(options, secrets, clock, migrations);
        await SetStatusAsync(tenant, "migrating", null, actor, cancellationToken).ConfigureAwait(false);
        try
        {
            IEnumerable<string> modules = tenant.InstalledModules.Count == 0 ? [MigrationSet.Kernel] : tenant.InstalledModules;
            SchemaMigrationResult result;
            Access.AccessSetupResult access;
            Itg.ImportSetupResult imports;
            Metadata.ShippedSetupResult choices, texts;
            await using (var owner = await provisioner.OpenTenantAsync(tenant, TenantLogins.Owner, cancellationToken).ConfigureAwait(false))
            {
                result = await TenantSchemaMigrator.ApplyAsync(owner, migrations.TenantScripts(modules), clock, BaselineSeed.SystemUserId, cancellationToken).ConfigureAwait(false);
                await Identity.IdentitySetup.EnsureAsync(owner, secrets, tenant.Code, migrations.AccessFolders(modules), cancellationToken).ConfigureAwait(false);
                access = await Access.AccessSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Numbering.NumberingSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Workflow.WorkflowSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Jobs.JobSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Notifications.NotificationSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                imports = await Itg.ImportSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                choices = await Metadata.OptionListSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                texts = await Documents.Templates.TemplateSeedSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
                await Setup.SetupTaskSetup.EnsureAsync(owner, null, migrations.AccessFolders(modules), clock.UtcNow, cancellationToken).ConfigureAwait(false);
            }

            await provisioner.RecordVersionsAsync(actor, tenant, result, cancellationToken).ConfigureAwait(false);
            await SetStatusAsync(tenant, "ready", null, actor, cancellationToken).ConfigureAwait(false);
            await AuditAsync(actor, "tenant.migrate", tenant, new { code = tenant.Code, applied = result.Applied, schema_version = result.SchemaVersion, warnings = access.ProtectedRoleProblems, grants_revoked = access.GrantsRevoked, roles_holding_excluded = access.RolesHoldingExcluded, roles_lacking = access.RolesLackingAnnounced, switches_off = access.SwitchesOff, sending_names = access.SendingNames, import_templates_leaving_out = imports.LeavingOut, document_templates_kept = texts.Kept, choices_kept = choices.Kept, no_administrator_of_all_companies = access.NoAdministratorOfAllCompanies, accounts_past_their_last_day = access.AccountsPastTheirLastDay.Count, all_administrators_ended = access.AllAdministratorsEnded, no_administrator_stays = access.NoAdministratorStays }, cancellationToken).ConfigureAwait(false);
            return new TenantMigrationOutcome(tenant.Code, true, result.Applied, result.SchemaVersion, null) { Warnings = access.ProtectedRoleProblems, GrantsRevoked = access.GrantsRevoked, RolesHoldingExcluded = access.RolesHoldingExcluded, RolesLackingAnnounced = access.RolesLackingAnnounced, SwitchesOff = access.SwitchesOff, SendingNames = access.SendingNames, ImportTemplatesLeavingOut = imports.LeavingOut, DocumentTemplatesKept = texts.Kept, ChoicesKept = choices.Kept, NoAdministratorOfAllCompanies = access.NoAdministratorOfAllCompanies, AccountsPastTheirLastDay = access.AccountsPastTheirLastDay, AllAdministratorsEnded = access.AllAdministratorsEnded, NoAdministratorStays = access.NoAdministratorStays, Authenticator = access.Authenticator };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (code, text) = MigrationFailure.Describe(ex);
            await SetStatusAsync(tenant, "maintenance", $"{maintenanceSource}: {code}", actor, CancellationToken.None).ConfigureAwait(false);
            await AuditAsync(actor, "tenant.migrate.failed", tenant, new { code = tenant.Code, error_code = code, error = text }, CancellationToken.None).ConfigureAwait(false);
            return new TenantMigrationOutcome(tenant.Code, false, 0, null, ex.Message) { ErrorCode = code, ErrorText = text };
        }
    }

    /// <summary>The release must still read every stored entitlement, or its customers would be locked (S1.09b review finding 2).</summary>
    public async Task EnsureEntitlementsReadableAsync(string? onlyTenantCode, CancellationToken cancellationToken)
    {
        await using var controlPlane = new NpgsqlConnection(options.ConnectionString);
        await controlPlane.OpenAsync(cancellationToken).ConfigureAwait(false);
        // Entitlements are the customer's, shared by its copies (S1.63b): a copy's runtime code checks its customer's.
        await Entitlements.StoredEntitlementCheck.EnsureReadableAsync(controlPlane, onlyTenantCode is null ? null : EnvironmentCodes.Split(onlyTenantCode).Customer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Every served customer database (S1.63b, R-757): production and each masked UAT or sandbox copy, by its runtime code (<c>acme</c>, <c>acme-uat</c>), so an
    /// upgrade never leaves a copy on the previous schema; <c>--tenant acme</c> names production only and <c>--tenant acme-uat</c> the copy.
    /// </summary>
    private async Task<List<ResolvedTenant>> TenantsAsync(string? onlyTenantCode, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var codes = new List<string>();
        await using (var command = Sql.Command(connection, null, """
            select case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end
            from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id
            where t.status in ('active', 'suspended', 'offboarding') and d.status in ('ready', 'migrating', 'maintenance')
              and (d.env_type = 'production' or d.masked_at is not null)
              and ($1::text is null or (case when d.env_type = 'production' then t.code else t.code || '-' || d.env_type end) = $1)
            order by t.code, d.env_type
            """, [onlyTenantCode]))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                codes.Add(reader.GetString(0));
            }
        }

        var tenants = new List<ResolvedTenant>();
        foreach (var code in codes)
        {
            tenants.Add((await TenantDirectory.FindByCodeAsync(connection, code, cancellationToken).ConfigureAwait(false))!);
        }

        return tenants;
    }

    /// <summary>
    /// Sets the database's status. Maintenance keeps its reason and start (S1.63a); ready clears them. Migrating never replaces maintenance (S1.63a
    /// review M1): a database switched off because its schema may be half migrated stays switched off for its users while it is migrated again, and is
    /// served only when the migration has succeeded.
    /// </summary>
    private async Task SetStatusAsync(ResolvedTenant tenant, string status, string? maintenanceReason, PlatformActor actor, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await Sql.ExecuteAsync(connection, null, """
            update cp.tenant_databases
            set status = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1,
                maintenance_reason = case $2 when 'maintenance' then $5::text when 'ready' then null else maintenance_reason end,
                maintenance_since = case $2 when 'maintenance' then coalesce(maintenance_since, $3) when 'ready' then null else maintenance_since end
            where id = $1 and (status <> $2 or $2 = 'maintenance') and not ($2 = 'migrating' and status = 'maintenance')
            """, cancellationToken, tenant.TenantDatabaseId, status, clock.UtcNow, actor.Id, maintenanceReason).ConfigureAwait(false);
    }

    private async Task AuditAsync(PlatformActor actor, string action, ResolvedTenant tenant, object details, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(connection, null, clock, actor, action, tenant.TenantId, details, cancellationToken).ConfigureAwait(false);
    }
}
