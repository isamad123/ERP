using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Contracts.Security;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>One module's access manifest (slice S1.06): its permission codes and the baseline roles it ships or extends.</summary>
public sealed class AccessManifest
{
    /// <summary>The folder the manifest was read from.</summary>
    public string Module { get; init; } = string.Empty;

    public List<PermissionDefinition> Permissions { get; } = [];

    public List<BaselineRole> Roles { get; } = [];

    public List<BaselineScope> DataScopes { get; } = [];

    /// <summary>Permissions (codes or patterns) that only the shipped roles naming them are meant to hold: <c>migrate</c> names every other role that does (S1.81c, R-1928).</summary>
    public List<string> Reserved { get; } = [];

    /// <summary>
    /// Permissions the shipped roles lacked in an earlier release although their pages need them: <c>migrate</c> gives them to untouched roles as any other, and names every role the
    /// customer changed or copied that still lacks one (R-3261), because nothing else would tell its administrator.
    /// </summary>
    public List<string> Announced { get; } = [];

    /// <summary>
    /// Resources whose reach or field rules a shipped role gained together with those permissions: a customer's own version of the role without its own reach or rule there is named too, because a right
    /// whose reach fits no row answers "none exist" (R-3615).
    /// </summary>
    public List<string> AnnouncedRules { get; } = [];

    /// <summary>Switches a new right of a shipped role leans on: <c>migrate</c> names every company where one is off (R-3611).</summary>
    public List<AnnouncedSwitch> AnnouncedSwitches { get; } = [];

    /// <summary>Columns of a list that are personal from this release on: <c>migrate</c> names every schedule and file exchange that sent one, because its files leave it out from now on (R-3902).</summary>
    public List<AnnouncedColumns> AnnouncedColumns { get; } = [];

    /// <summary>
    /// Reads <c>permissions.g.json</c> (generated), <c>permissions.json</c> (a module's hand-written permissions: the actions of
    /// its purpose-built services, slice S1.20a, CR-076) and <c>baseline-roles.json</c> (hand-written data) of a folder.
    /// </summary>
    public static AccessManifest Load(string folder)
    {
        var manifest = new AccessManifest { Module = folder };
        foreach (var name in new[] { "permissions.g.json", "permissions.json" })
        {
            var permissions = Path.Combine(folder, name);
            if (File.Exists(permissions))
            {
                var file = JsonSerializer.Deserialize<PermissionFile>(File.ReadAllText(permissions)) ?? throw new InvalidDataException(permissions + " is empty.");
                manifest.Permissions.AddRange(file.Permissions.Select(p => new PermissionDefinition(p.Code, p.Module, p.DescriptionKey, p.Sensitive, p.ApiClient)));
            }
        }

        var roles = Path.Combine(folder, "baseline-roles.json");
        if (File.Exists(roles))
        {
            var file = JsonSerializer.Deserialize<RolesFile>(File.ReadAllText(roles)) ?? throw new InvalidDataException(roles + " is empty.");
            manifest.Roles.AddRange(file.Roles);
            manifest.DataScopes.AddRange(file.DataScopes ?? []);
            manifest.Reserved.AddRange(file.Reserved ?? []);
            manifest.Announced.AddRange(file.Announced ?? []);
            manifest.AnnouncedRules.AddRange(file.AnnouncedRules ?? []);
            manifest.AnnouncedSwitches.AddRange(file.AnnouncedSwitches ?? []);
            manifest.AnnouncedColumns.AddRange(file.AnnouncedColumns ?? []);
        }

        return manifest;
    }

    private sealed class PermissionFile
    {
        [JsonPropertyName("permissions")]
        public List<PermissionEntry> Permissions { get; init; } = [];
    }

    private sealed class PermissionEntry
    {
        [JsonPropertyName("code")]
        public string Code { get; init; } = string.Empty;

        [JsonPropertyName("module")]
        public string Module { get; init; } = string.Empty;

        [JsonPropertyName("descriptionKey")]
        public string DescriptionKey { get; init; } = string.Empty;

        [JsonPropertyName("sensitive")]
        public bool Sensitive { get; init; }

        /// <summary>The manifest flag <c>api_client</c> (slice S1.27c).</summary>
        [JsonPropertyName("apiClient")]
        public bool ApiClient { get; init; }
    }

    private sealed class RolesFile
    {
        [JsonPropertyName("roles")]
        public List<BaselineRole> Roles { get; init; } = [];

        [JsonPropertyName("data_scopes")]
        public List<BaselineScope>? DataScopes { get; init; }

        [JsonPropertyName("reserved")]
        public List<string>? Reserved { get; init; }

        [JsonPropertyName("announced")]
        public List<string>? Announced { get; init; }

        [JsonPropertyName("announced_rules")]
        public List<string>? AnnouncedRules { get; init; }

        [JsonPropertyName("announced_switches")]
        public List<AnnouncedSwitch>? AnnouncedSwitches { get; init; }

        [JsonPropertyName("announced_columns")]
        public List<AnnouncedColumns>? AnnouncedColumns { get; init; }
    }
}

/// <summary>Columns of some lists that became personal.</summary>
public sealed class AnnouncedColumns
{
    /// <summary>The export types.</summary>
    [JsonPropertyName("lists")]
    public List<string> Lists { get; init; } = [];

    [JsonPropertyName("columns")]
    public List<string> Columns { get; init; } = [];
}

/// <summary>An on/off setting (as shipped: on) and, for the operator, what is different now where it is off.</summary>
public sealed class AnnouncedSwitch
{
    [JsonPropertyName("setting")]
    public string Setting { get; init; } = string.Empty;

    [JsonPropertyName("why")]
    public string Why { get; init; } = string.Empty;
}

/// <summary>A shipped role (or an extension of another module's role when <see cref="Extends"/> is set).</summary>
public sealed class BaselineRole
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public Dictionary<string, string>? Name { get; init; }

    [JsonPropertyName("extends")]
    public bool Extends { get; init; }

    /// <summary>Codes or patterns; <c>*</c> stands for any text (for example <c>org.*.read</c>).</summary>
    [JsonPropertyName("permissions")]
    public List<string> Permissions { get; init; } = [];

    /// <summary>
    /// Codes or patterns the role never gets, whatever a pattern of <see cref="Permissions"/> matches, in any module's entry for the role (S1.81c, R-1927): a wildcard also
    /// matches permissions added later, so what a ruling reserves to another role is named here. An untouched role loses them at the next migrate.
    /// </summary>
    [JsonPropertyName("except")]
    public List<string>? Except { get; init; }

    /// <summary>Resource (or <c>*</c>) to the code of a baseline data scope.</summary>
    [JsonPropertyName("scopes")]
    public Dictionary<string, string>? Scopes { get; init; }

    [JsonPropertyName("fields")]
    public List<BaselineField>? Fields { get; init; }
}

public sealed class BaselineField
{
    [JsonPropertyName("resource")]
    public string Resource { get; init; } = string.Empty;

    [JsonPropertyName("field")]
    public string Field { get; init; } = string.Empty;

    [JsonPropertyName("access")]
    public string Access { get; init; } = string.Empty;
}

public sealed class BaselineScope
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public Dictionary<string, string> Name { get; init; } = [];
}

/// <summary>What one run of <see cref="AccessSetup.EnsureAsync"/> changed (for the migrator's output and the tests).</summary>
public sealed record AccessSetupResult(int PermissionsAdded, int PermissionsRetired, int RolesAdded, int GrantsAdded, IReadOnlyList<string> EditedRolesLeftAlone)
{
    /// <summary>
    /// Mandatory permissions the protected Tenant Admin role still lacks after this run (CR-024). Tenant administration
    /// cannot cause this; only a direct database change can. An unedited role gets them back from the baseline top-up
    /// above; for an edited one <c>migrate</c> only reports it, and a platform Super Admin runs <c>tenant admin-role-repair</c>.
    /// </summary>
    public IReadOnlyList<string> ProtectedRoleProblems { get; init; } = [];

    /// <summary>Permissions taken from untouched baseline roles because the shipped role excludes them (S1.81c, R-1928).</summary>
    public int GrantsRevoked { get; init; }

    /// <summary>
    /// Roles the customer changed, or made as a copy of a baseline role, that hold a permission the shipped role excludes, and every role of any origin that holds a reserved
    /// permission without being a shipped holder (<see cref="AccessManifest.Reserved"/>), as "code holds a, b" lines (R-1928). They are the customer's (FR-ADM-ROL-03): never changed here, named so that its administrator can decide.
    /// </summary>
    public IReadOnlyList<string> RolesHoldingExcluded { get; init; } = [];

    /// <summary>
    /// Roles the customer changed, or made as a copy of a shipped role, that lack a permission the shipped role gained because its pages need it
    /// (<see cref="AccessManifest.Announced"/>), as "code lacks a, b" lines (R-3261). Never changed here, named so that the customer's administrator can add it.
    /// </summary>
    public IReadOnlyList<string> RolesLackingAnnounced { get; init; } = [];

    /// <summary>Where a switch a new right leans on is off (<see cref="AccessManifest.AnnouncedSwitches"/>), as "key is off for company A, B: why" lines (R-3611). Named by <c>migrate</c>, never changed here.</summary>
    public IReadOnlyList<string> SwitchesOff { get; init; } = [];

    /// <summary>Active report schedules and outgoing file exchanges set up with a column that is personal now (<see cref="AccessManifest.AnnouncedColumns"/>, R-3902), by kind and name. Named by <c>migrate</c>, never changed here.</summary>
    public IReadOnlyList<string> SendingNames { get; init; } = [];

    /// <summary>The customer has several companies and tenant administrators, but none of all companies: nobody there changes what the companies share (S1.94, R-2981). Named by <c>migrate</c>, never changed here.</summary>
    public bool NoAdministratorOfAllCompanies { get; init; }

    /// <summary>User names, with the date, of the accounts still open whose last day is over: they no longer sign in and the next daily job disables them (S1.94b, R-3110). Named by <c>migrate</c>.</summary>
    public IReadOnlyList<string> AccountsPastTheirLastDay { get; init; } = [];

    /// <summary>The last day of every active tenant administrator is over (S1.94b): nobody there can sign in as one.</summary>
    public bool AllAdministratorsEnded { get; init; }

    /// <summary>What this run did about the box "needs an authenticator app" of the users (G28, R-3453); null when there was nothing to do.</summary>
    public AuthenticatorUpgrade? Authenticator { get; init; }

    /// <summary>No active tenant administrator is without an end date, or none of all companies (S1.94b, R-3182): on the day after the last of these dates nobody can administer the customer.</summary>
    public bool NoAdministratorStays { get; init; }
}

/// <summary>
/// Access set-up of a customer database, run after its migrations by provisioning and by the migrator's <c>migrate</c>
/// command (slice S1.06 build items 1 and 3, CR-020):
/// <list type="number">
/// <item>Permission registry (FR-KRN-IAM-10): every installed module's codes plus the identity and access-control codes
/// are written into iam.permissions by code; codes no module declares any more get <c>retired_at</c> (never deleted,
/// they grant nothing).</item>
/// <item>Baseline data scopes (all, own, direct team, subtree) by code.</item>
/// <item>Baseline roles (FR-ADM-ROL-03, Q8): missing roles are added; permissions, scopes and field rules are added only
/// to baseline roles the customer has never changed (every change made through the role services is stamped with the
/// person's id, so <c>updated_by</c> is still the system user only for untouched roles). The only thing ever removed is a permission the
/// shipped role excludes by name (<see cref="BaselineRole.Except"/>, S1.81c), and only from an untouched role.</item>
/// </list>
/// Idempotent: a second run changes nothing.
/// </summary>
public static class AccessSetup
{
    public static IReadOnlyList<PermissionDefinition> HandWritten { get; } = [.. IdentityPermissions.All, .. AccessControlPermissions.All, .. Contracts.Audit.AuditPermissions.All, .. Contracts.Numbering.NumberingPermissions.All, .. Contracts.Settings.SettingsPermissions.All, .. Contracts.Entitlements.LicencePermissions.All, .. Contracts.Workflow.WorkflowPermissions.All, .. Contracts.Jobs.JobPermissions.All, .. Contracts.Notifications.NotificationPermissions.All, .. Contracts.Documents.DocumentPermissions.All, .. Contracts.Documents.TemplatePermissions.All, .. Contracts.Documents.PrintPermissions.All, .. Contracts.Views.ViewPermissions.All, .. Contracts.Metadata.MetadataPermissions.All, .. Contracts.Metadata.StatusModelPermissions.All, .. Contracts.Metadata.CustomObjectPermissions.All, .. Contracts.Itg.ImportPermissions.All, .. Contracts.Itg.ExportPermissions.All, .. Contracts.Setup.SetupPermissions.All, .. Contracts.Packs.PackPermissions.All, .. Contracts.Access.ApiClientPermissions.All, .. Contracts.Identity.DevicePermissions.All, .. Contracts.Texts.TextPermissions.All, .. Contracts.Access.SupportGrantPermissions.All, .. Contracts.Access.SodPermissions.All, .. Contracts.Access.SecurityAdminPermissions.All, .. Contracts.Itg.WebhookPermissions.All, .. Contracts.Org.CompanyRelationshipPermissions.All, .. Contracts.Org.FiscalCalendarPermissions.All, .. Contracts.Org.CurrencyPermissions.All, .. Contracts.Texts.TranslationPermissions.All, .. Contracts.Itg.ReportSchedulePermissions.All, .. Contracts.Itg.PortableExportPermissions.All, .. Contracts.Itg.FileExchangePermissions.All, .. Contracts.Itg.ConnectorPermissions.All, .. Contracts.Views.HomeLayoutPermissions.All];

    public static async Task<AccessSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(manifestFolders);
        var manifests = manifestFolders.Select(AccessManifest.Load).ToList();
        var own = transaction is null;
        var tx = transaction ?? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One set-up at a time per customer database (provisioning and migrate may overlap).
            await Exec(connection, tx, "select pg_advisory_xact_lock(hashtext('iam.access_setup'))", cancellationToken).ConfigureAwait(false);
            var permissions = HandWritten.Concat(manifests.SelectMany(m => m.Permissions)).GroupBy(p => p.Code, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var upgrade = await AuthenticatorUpgrade.BeforeAsync(connection, tx, now, cancellationToken).ConfigureAwait(false);
            var (added, retired) = await RegisterAsync(connection, tx, permissions, EverydayReach(manifests, permissions.Select(p => p.Code).ToList()), now, cancellationToken).ConfigureAwait(false);
            await ScopesAsync(connection, tx, manifests.SelectMany(m => m.DataScopes), now, cancellationToken).ConfigureAwait(false);
            var (rolesAdded, grants, edited, revoked, holding, lacking) = await RolesAsync(connection, tx, manifests, permissions.Select(p => p.Code).ToList(), now, cancellationToken).ConfigureAwait(false);
            var switchesOff = await SwitchesOffAsync(connection, tx, manifests.SelectMany(m => m.AnnouncedSwitches), cancellationToken).ConfigureAwait(false);
            var sendingNames = await SendingNamesAsync(connection, tx, manifests.SelectMany(m => m.AnnouncedColumns), cancellationToken).ConfigureAwait(false);
            var problems = await ProtectedRoleProblemsAsync(connection, tx, cancellationToken).ConfigureAwait(false);
            var nobodyForAll = await SecondCompanyRule.NobodyForAllAsync(connection, tx, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            var customerToday = await AccountEnd.TodayAsync(connection, tx, now, cancellationToken).ConfigureAwait(false);
            var allEnded = await TenantAdminGuard.AllEndedAsync(connection, tx, DateOnly.FromDateTime(now.UtcDateTime), customerToday, cancellationToken).ConfigureAwait(false);
            var nobodyStays = await TenantAdminGuard.NobodyStaysAsync(connection, tx, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
            var past = new List<string>();
            await using (var command = IdentityDb.Command(connection, tx, """
                select username || ' (' || to_char(access_valid_to, 'YYYY-MM-DD') || ')' from iam.users
                where access_valid_to < $1 and status in ('active', 'locked') and not is_deleted and not is_system order by lower(username)
                """, customerToday))
            {
                past.AddRange(await AccessDb.TextsAsync(command, cancellationToken).ConfigureAwait(false));
            }

            var authenticator = await upgrade.AfterAsync(connection, tx, now, cancellationToken).ConfigureAwait(false);
            if (own)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new AccessSetupResult(added, retired, rolesAdded, grants, edited) { ProtectedRoleProblems = problems, GrantsRevoked = revoked, RolesHoldingExcluded = holding, RolesLackingAnnounced = lacking, SwitchesOff = switchesOff, SendingNames = sendingNames, NoAdministratorOfAllCompanies = nobodyForAll, AccountsPastTheirLastDay = past, AllAdministratorsEnded = allEnded, NoAdministratorStays = nobodyStays, Authenticator = authenticator };
        }
        finally
        {
            if (own)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The shipped role every person of the customer holds: what it gives is the measure of an ordinary role (G28, R-3450; product owner, R-3417).</summary>
    public const string EverydayRole = "employee";

    /// <summary>The reach (<c>own</c> or <c>all</c>) with which the shipped role Employee gives each of its rights, from the manifests and never from the customer's own version of the role.</summary>
    public static IReadOnlyDictionary<string, string> EverydayReach(IReadOnlyList<AccessManifest> manifests, IReadOnlyList<string> codes)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        var role = manifests.SelectMany(m => m.Roles).Where(r => string.Equals(r.Code, EverydayRole, StringComparison.OrdinalIgnoreCase)).ToList();
        if (role.TrueForAll(r => r.Extends))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal); // the module that ships it is not installed
        }

        var kinds = manifests.SelectMany(m => m.DataScopes).DistinctBy(s => s.Code, StringComparer.OrdinalIgnoreCase).ToDictionary(s => s.Code, s => s.Kind, StringComparer.OrdinalIgnoreCase);
        var scopes = role.SelectMany(r => r.Scopes ?? []).DistinctBy(s => s.Key).ToDictionary(s => s.Key, s => kinds.GetValueOrDefault(s.Value), StringComparer.Ordinal);
        var reach = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var code in role.SelectMany(r => r.Permissions).SelectMany(p => Matching(p, codes)).Except(role.SelectMany(r => r.Except ?? []).SelectMany(p => Matching(p, codes)), StringComparer.Ordinal))
        {
            var kind = scopes.GetValueOrDefault(AccessDb.ResourceOf(code)) ?? scopes.GetValueOrDefault(RoleRules.AnyResource);
            if (kind is ScopeRule.Own or ScopeRule.All)
            {
                reach[code] = kind;
            }
        }

        return reach;
    }

    private static async Task<(int Added, int Retired)> RegisterAsync(NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<PermissionDefinition> permissions, IReadOnlyDictionary<string, string> everyday, DateTimeOffset now, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        var added = 0;
        foreach (var p in permissions)
        {
            var description = JsonSerializer.Serialize(new Dictionary<string, string> { ["key"] = p.DescriptionKey });
            await using var command = Command(c, tx, """
                insert into iam.permissions (id, code, module_id, description_i18n, is_sensitive, is_api_client, everyday_scope, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $8, $9, $6, $7, $6, $7)
                on conflict (code) do update set module_id = excluded.module_id, description_i18n = excluded.description_i18n,
                    is_sensitive = excluded.is_sensitive, is_api_client = excluded.is_api_client, everyday_scope = excluded.everyday_scope, retired_at = null, updated_at = excluded.updated_at, updated_by = excluded.updated_by,
                    row_version = iam.permissions.row_version + 1
                where (iam.permissions.module_id, iam.permissions.description_i18n, iam.permissions.is_sensitive, iam.permissions.is_api_client, iam.permissions.everyday_scope, iam.permissions.retired_at)
                    is distinct from (excluded.module_id, excluded.description_i18n, excluded.is_sensitive, excluded.is_api_client, excluded.everyday_scope, null::timestamptz)
                returning (xmax = 0)
                """, Guid.CreateVersion7(now), p.Code, p.ModuleId, new Json(description), p.IsSensitive, now, system, p.IsApiClient, everyday.GetValueOrDefault(p.Code));
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
            {
                added++;
            }
        }

        await using var retire = Command(c, tx, """
            update iam.permissions set retired_at = $2, updated_at = $2, updated_by = $3, row_version = row_version + 1
            where retired_at is null and not (code = any($1))
            """, permissions.Select(p => p.Code).ToArray(), now, system);
        var retired = await retire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return (added, retired);
    }

    private static async Task ScopesAsync(NpgsqlConnection c, NpgsqlTransaction tx, IEnumerable<BaselineScope> scopes, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var scope in scopes)
        {
            await using var command = Command(c, tx, """
                insert into iam.data_scopes (id, code, name_i18n, kind, definition, created_at, created_by, updated_at, updated_by)
                select $1, $2, $3, $4, '{}'::jsonb, $5, $6, $5, $6
                where not exists (select 1 from iam.data_scopes where lower(code) = lower($2))
                """, Guid.CreateVersion7(now), scope.Code, new Json(JsonSerializer.Serialize(scope.Name)), scope.Kind, now, BaselineSeed.SystemUserId);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<(int RolesAdded, int Grants, IReadOnlyList<string> Edited, int Revoked, IReadOnlyList<string> HoldingExcluded, IReadOnlyList<string> LackingAnnounced)> RolesAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, IReadOnlyList<AccessManifest> manifests, IReadOnlyList<string> codes, DateTimeOffset now, CancellationToken ct)
    {
        var system = BaselineSeed.SystemUserId;
        int rolesAdded = 0, grants = 0, revoked = 0;
        var edited = new List<string>();
        var holding = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var lacking = new List<string>();
        var announced = manifests.SelectMany(m => m.Announced).Distinct(StringComparer.Ordinal).ToArray();
        var rules = manifests.SelectMany(m => m.AnnouncedRules).ToHashSet(StringComparer.Ordinal);
        var definitions = manifests.SelectMany(m => m.Roles).ToList();
        foreach (var group in definitions.GroupBy(r => r.Code, StringComparer.OrdinalIgnoreCase))
        {
            var main = group.FirstOrDefault(r => !r.Extends);
            if (main is null)
            {
                continue; // an extension of a role whose module is not installed
            }

            await using (var insert = Command(c, tx, """
                insert into iam.roles (id, code, name_i18n, source, baseline_code, created_at, created_by, updated_at, updated_by)
                select $1, $2, $3, 'module', $2, $4, $5, $4, $5
                where not exists (select 1 from iam.roles where lower(code) = lower($2) and not is_deleted)
                """, Guid.CreateVersion7(now), main.Code, new Json(JsonSerializer.Serialize(main.Name ?? new() { ["en"] = main.Code })), now, system))
            {
                rolesAdded += await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            Guid roleId;
            bool untouched;
            await using (var read = Command(c, tx, "select id, updated_by = $2 and created_by = $2 from iam.roles where lower(code) = lower($1) and not is_deleted for update", main.Code, system))
            await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                await reader.ReadAsync(ct).ConfigureAwait(false);
                roleId = reader.GetGuid(0);
                untouched = reader.GetBoolean(1);
            }

            var excluded = group.SelectMany(r => r.Except ?? []).SelectMany(pattern => Matching(pattern, codes)).Distinct(StringComparer.Ordinal).ToArray();
            await HoldingExcludedAsync(c, tx, untouched ? roleId : null, main.Code, excluded, holding, ct).ConfigureAwait(false);
            var expected = group.SelectMany(r => r.Permissions).SelectMany(pattern => Matching(pattern, announced)).Except(excluded, StringComparer.Ordinal).ToArray();
            var reach = group.SelectMany(r => r.Scopes ?? []).Where(s => rules.Contains(s.Key)).DistinctBy(s => s.Key).ToList();
            var fieldRules = group.SelectMany(r => r.Fields ?? []).Where(f => rules.Contains(f.Resource)).DistinctBy(f => (f.Resource, f.Field)).ToList();
            lacking.AddRange(await LackingAsync(c, tx, untouched ? roleId : null, main.Code, expected, reach, fieldRules, ct).ConfigureAwait(false));
            if (!untouched)
            {
                edited.Add(main.Code); // the customer changed it: proposals for edited roles come with the pack loader (S1.23)
                continue;
            }

            // Names follow the shipped text while the customer has not changed the role.
            await Exec(c, tx, "update iam.roles set name_i18n = $2, row_version = row_version + 1 where id = $1 and name_i18n is distinct from $2", ct, roleId, new Json(JsonSerializer.Serialize(main.Name ?? new() { ["en"] = main.Code }))).ConfigureAwait(false);

            var wanted = group.SelectMany(r => r.Permissions).SelectMany(pattern => Matching(pattern, codes)).Except(excluded, StringComparer.Ordinal).ToArray();
            revoked += await RevokeAsync(c, tx, roleId, main.Code, excluded, now, ct).ConfigureAwait(false);
            await using (var grant = Command(c, tx, """
                insert into iam.role_permissions (role_id, permission_id)
                select $1, p.id from iam.permissions p where p.code = any($2) and p.retired_at is null
                on conflict do nothing
                """, roleId, wanted))
            {
                grants += await grant.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var (resource, scopeCode) in group.SelectMany(r => r.Scopes ?? []))
            {
                grants += await ExecCount(c, tx, """
                    insert into iam.role_data_scopes (role_id, resource_type, data_scope_id)
                    select $1, $2, s.id from iam.data_scopes s where lower(s.code) = lower($3)
                    on conflict do nothing
                    """, ct, roleId, resource, scopeCode).ConfigureAwait(false);
            }

            foreach (var field in group.SelectMany(r => r.Fields ?? []))
            {
                grants += await ExecCount(c, tx, """
                    insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                    on conflict (role_id, resource_type, field_key) do nothing
                    """, ct, Guid.CreateVersion7(now), roleId, field.Resource, field.Field, field.Access, now, system).ConfigureAwait(false);
            }
        }

        foreach (var permission in manifests.SelectMany(m => m.Reserved).SelectMany(pattern => Matching(pattern, codes)).Distinct(StringComparer.Ordinal))
        {
            var holders = definitions.Where(d => d.Permissions.Contains(permission, StringComparer.Ordinal)).Select(d => d.Code.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();
            await HoldingReservedAsync(c, tx, permission, holders, holding, ct).ConfigureAwait(false);
        }

        return (rolesAdded, grants, edited, revoked, [.. holding.Select(h => $"{h.Key} holds {string.Join(", ", h.Value)}")], lacking);
    }

    /// <summary>Takes the excluded permissions from an untouched baseline role and records the change in the customer's audit trail as any other role change (S1.81c, R-1928).</summary>
    private static async Task<int> RevokeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, string code, string[] excluded, DateTimeOffset now, CancellationToken ct)
    {
        if (excluded.Length == 0)
        {
            return 0;
        }

        var removed = new List<string>();
        await using (var command = Command(c, tx, """
            delete from iam.role_permissions rp using iam.permissions p where rp.permission_id = p.id and rp.role_id = $1 and p.code = any($2) returning p.code
            """, roleId, excluded))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                removed.Add(reader.GetString(0));
            }
        }

        if (removed.Count > 0)
        {
            removed.Sort(StringComparer.Ordinal);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.RolePermissionsChanged, "iam.role", roleId, BaselineSeed.SystemUserId, now,
                new { code, added = Array.Empty<string>(), removed, reason = "The shipped role no longer includes these permissions." }, ct).ConfigureAwait(false);
        }

        return removed.Count;
    }

    /// <summary>The customer's own versions of a baseline role (the edited role itself and the copies made of it) that hold a permission the shipped role excludes.</summary>
    private static async Task HoldingExcludedAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, Guid? untouchedRole, string code, string[] excluded, SortedDictionary<string, SortedSet<string>> holding, CancellationToken ct)
    {
        if (excluded.Length == 0)
        {
            return;
        }

        await using var command = Command(c, tx, """
            select r.code, p.code from iam.roles r
            join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
            where not r.is_deleted and (lower(r.code) = lower($1) or lower(r.baseline_code) = lower($1)) and p.code = any($2) and r.id is distinct from $3::uuid
            """, code, excluded, untouchedRole);
        await NameAsync(command, holding, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The customer's own versions of a shipped role (the edited role itself and the copies made of it) that lack a permission the shipped role gained (R-3261), or the reach or field rule that came
    /// with it (R-3615). A reach or rule the customer set for the resource themselves is theirs, whatever it says, and so is a general reach that is the same.
    /// </summary>
    private static async Task<List<string>> LackingAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, Guid? untouchedRole, string code, string[] expected, IReadOnlyList<KeyValuePair<string, string>> reach, IReadOnlyList<BaselineField> fields, CancellationToken ct)
    {
        await using var command = Command(c, tx, """
            with own as (
                select r.id, r.code from iam.roles r
                where not r.is_deleted and r.is_active and (lower(r.code) = lower($1) or lower(r.baseline_code) = lower($1)) and r.id is distinct from $3::uuid
            ), lacks as (
                select o.code, 1 as part, x.code as what from own o cross join unnest($2::text[]) x(code)
                where not exists (select 1 from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = o.id and p.code = x.code)
                union all
                select o.code, 2, 'the reach "' || x.scope || '" on ' || x.resource from own o cross join unnest($4::text[], $5::text[]) x(resource, scope)
                where not exists (select 1 from iam.role_data_scopes rs join iam.data_scopes s on s.id = rs.data_scope_id
                                  where rs.role_id = o.id and (rs.resource_type = x.resource or (rs.resource_type = '*' and lower(s.code) = lower(x.scope))))
                union all
                select o.code, 3, 'the field rule ' || x.field || ' = ' || x.access || ' on ' || x.resource from own o cross join unnest($6::text[], $7::text[], $8::text[]) x(resource, field, access)
                where not exists (select 1 from iam.field_policies f where f.role_id = o.id and f.field_key = x.field and (f.resource_type = x.resource or (f.resource_type = '*' and f.access = x.access)))
            )
            select code || ' lacks ' || string_agg(what, ', ' order by part, what) from lacks group by code order by code
            """, code, expected, untouchedRole, reach.Select(r => r.Key).ToArray(), reach.Select(r => r.Value).ToArray(),
            fields.Select(f => f.Resource).ToArray(), fields.Select(f => f.Field).ToArray(), fields.Select(f => f.Access).ToArray());
        return [.. await AccessDb.TextsAsync(command, ct).ConfigureAwait(false)];
    }

    /// <summary>The companies where an announced switch is off: the company's own value, else the customer's, else a pack's, else on as shipped (R-3611).</summary>
    private static async Task<List<string>> SwitchesOffAsync(NpgsqlConnection c, NpgsqlTransaction tx, IEnumerable<AnnouncedSwitch> switches, CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var one in switches)
        {
            await using var command = Command(c, tx, """
                select o.code from org.companies o
                where not o.is_deleted and (select v.value from cfg.setting_values v
                    where v.setting_key = $1 and ((v.layer = 'company' and v.scope_id = o.id) or v.layer in ('tenant', 'pack'))
                    order by case v.layer when 'company' then 1 when 'tenant' then 2 else 3 end limit 1) = 'false'::jsonb
                order by o.code
                """, one.Setting);
            if (await AccessDb.TextsAsync(command, ct).ConfigureAwait(false) is { Count: > 0 } companies)
            {
                lines.Add($"{one.Setting} is off for company {string.Join(", ", companies)}: {one.Why}");
            }
        }

        return lines;
    }

    /// <summary>What sends a file by itself and was set up with a column that is personal now (R-3902): its files leave the column out, which whoever receives them has to know.</summary>
    private static async Task<List<string>> SendingNamesAsync(NpgsqlConnection c, NpgsqlTransaction tx, IEnumerable<AnnouncedColumns> announced, CancellationToken ct)
    {
        var pairs = announced.SelectMany(a => a.Lists.SelectMany(l => a.Columns.Select(col => (List: l, Column: col)))).ToList();
        if (pairs.Count == 0)
        {
            return [];
        }

        await using var command = Command(c, tx, """
            with sent as (
                select 'report schedule' as kind, name, source, definition from itg.report_schedules where status = 'active'
                union all
                select 'file exchange', name, source, definition from itg.file_exchanges where status = 'active' and direction = 'outbound')
            select s.kind || ' "' || s.name || '" (' || s.source || ')' from sent s
            where exists (select 1 from unnest($1::text[], $2::text[]) p(list, col) where p.list = s.source and coalesce(s.definition->'columns', '[]'::jsonb) ? p.col)
            order by 1
            """, pairs.Select(p => p.List).ToArray(), pairs.Select(p => p.Column).ToArray());
        return [.. await AccessDb.TextsAsync(command, ct).ConfigureAwait(false)];
    }

    /// <summary>Every role, whoever made it (by hand, from a role pack, as a copy), that holds a reserved permission and is not one of its shipped holders (review S1.81c M1).</summary>
    private static async Task HoldingReservedAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, string permission, string[] holders, SortedDictionary<string, SortedSet<string>> holding, CancellationToken ct)
    {
        await using var command = Command(c, tx, """
            select r.code, p.code from iam.roles r
            join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
            where not r.is_deleted and p.code = $1 and not (lower(r.code) = any($2))
            """, permission, holders);
        await NameAsync(command, holding, ct).ConfigureAwait(false);
    }

    private static async Task NameAsync(NpgsqlCommand command, SortedDictionary<string, SortedSet<string>> holding, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var role = reader.GetString(0);
            if (!holding.TryGetValue(role, out var held))
            {
                holding[role] = held = new SortedSet<string>(StringComparer.Ordinal);
            }

            held.Add(reader.GetString(1));
        }
    }

    /// <summary>The mandatory permissions (CR-024) the protected Tenant Admin role lacks, as "tenant_admin lacks code" lines.</summary>
    public static async Task<IReadOnlyList<string>> ProtectedRoleProblemsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(c);
        var problems = new List<string>();
        foreach (var code in ProtectedRoles.Mandatory)
        {
#pragma warning disable CA2100 // constant SQL text; every value is a parameter
            await using var command = new NpgsqlCommand("""
                select exists (select 1 from iam.roles r join iam.role_permissions rp on rp.role_id = r.id join iam.permissions p on p.id = rp.permission_id
                               where lower(r.code) = lower($1) and not r.is_deleted and p.code = $2 and p.retired_at is null)
                """, c, tx);
#pragma warning restore CA2100
            command.Parameters.Add(new NpgsqlParameter { Value = ProtectedRoles.TenantAdmin });
            command.Parameters.Add(new NpgsqlParameter { Value = code });
            if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            {
                problems.Add($"{ProtectedRoles.TenantAdmin} lacks {code}");
            }
        }

        return problems;
    }

    /// <summary>The registered codes a manifest entry names: the code itself, or every code matching a pattern with <c>*</c>.</summary>
    public static IEnumerable<string> Matching(string pattern, IEnumerable<string> codes)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        if (!pattern.Contains('*', StringComparison.Ordinal))
        {
            return codes.Where(c => string.Equals(c, pattern, StringComparison.Ordinal));
        }

        var regex = new Regex("^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return codes.Where(c => regex.IsMatch(c));
    }

    private sealed record Json(string Text);

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction tx, string sql, params object?[] values)
    {
#pragma warning disable CA2100 // constant SQL text; every value is a parameter
        var command = new NpgsqlCommand(sql, c, tx);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(value switch
            {
                null => new NpgsqlParameter { Value = DBNull.Value },
                Json json => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = json.Text },
                string[] texts => new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text, Value = texts },
                _ => new NpgsqlParameter { Value = value },
            });
        }

        return command;
    }

    private static async Task Exec(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object?[] values) =>
        await ExecCount(c, tx, sql, ct, values).ConfigureAwait(false);

    private static async Task<int> ExecCount(NpgsqlConnection c, NpgsqlTransaction tx, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = Command(c, tx, sql, values);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
