using System.Text.Json;
using System.Text.Json.Serialization;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// One access-control change as data: what the requester asked for. It is applied at once, or stored as the payload of
/// an iam.maker_checker_requests row and applied by the approver in the approval's transaction (FR-KRN-IAM-14).
/// </summary>
internal sealed record AccessChange
{
    public const string SetPermissions = "iam.role.set_permissions";
    public const string SetDataScopes = "iam.role.set_data_scopes";
    public const string SetFieldPolicies = "iam.role.set_field_policies";
    public const string Assign = "iam.role.assign";
    public const string EndAssignment = "iam.role.end_assignment";
    public const string AssignGroup = "iam.group.assign";
    public const string EndGroupRole = "iam.group.end_role";
    public const string AddMember = "iam.group.add_member";
    public const string RemoveMember = "iam.group.remove_member";
    public const string SetSetting = "iam.setting.set";

    /// <summary>A change of a setting that needs approval (slice S1.09a, FR-ADM-SET-04); any key but <c>iam.*</c>.</summary>
    public const string ChangeSetting = "cfg.setting.change";

    /// <summary>Activation of a route version of a sensitive document type (slice S1.10 ruling Q10).</summary>
    public const string ActivateWorkflowVersion = "wf.version.activate";

    /// <summary>The change of a privileged user's e-mail address (S1.11b2 review finding 2, CR-062).</summary>
    public const string ChangeUserEmail = "iam.user.change_email";

    /// <summary>The box "needs an authenticator app" of a user unticked (G28, R-3452): it loosens a control, so a second person decides.</summary>
    public const string AuthenticatorOff = "iam.user.authenticator_off";

    /// <summary>A new, changed or removed company bank account (slice S1.14a, FR-KRN-IAM-14, CR-070).</summary>
    public const string SaveBankAccount = "org.bank_account.save";

    public const string DeleteBankAccount = "org.bank_account.delete";

    /// <summary>A segregation-of-duties rule added, changed or ended (slice S1.63c Build item 16): held for a second person while sensitive-role approval is on.</summary>
    public const string SodRuleChange = Contracts.Access.SodCodes.HeldKind;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public required string Kind { get; init; }

    public Guid? RoleId { get; init; }

    public Guid? UserId { get; init; }

    public Guid? GroupId { get; init; }

    public Guid? CompanyId { get; init; }

    /// <summary>The iam.user_roles or iam.user_group_roles row an end applies to.</summary>
    public Guid? AssignmentId { get; init; }

    public DateOnly? ValidFrom { get; init; }

    public DateOnly? ValidTo { get; init; }

    public DateOnly? EndDate { get; init; }

    /// <summary>
    /// The full permission list of a request stored before the S1.06 review follow-up; new requests carry
    /// <see cref="Added"/> and <see cref="Removed"/> instead, so approving never undoes a change made meanwhile (finding 7).
    /// </summary>
    public IReadOnlyList<string>? Permissions { get; init; }

    public IReadOnlyList<string>? Added { get; init; }

    public IReadOnlyList<string>? Removed { get; init; }

    public string? SettingKey { get; init; }

    public string? SettingLayer { get; init; }

    public Guid? SettingScopeId { get; init; }

    /// <summary>The new value as JSON text.</summary>
    public string? SettingValue { get; init; }

    /// <summary>The cfg.setting_values row the setting is written to (an existing row, or the id a new one gets).</summary>
    public Guid? SettingRowId { get; init; }

    /// <summary>True when the change removes the layer's value (reset to inherited, slice S1.09a); no value is given then.</summary>
    public bool SettingReset { get; init; }

    /// <summary>The history row a revert restores (slice S1.09a, FR-ADM-SET-06).</summary>
    public Guid? SettingRevertedFrom { get; init; }

    /// <summary>The draft route version an activation applies to (slice S1.10).</summary>
    public Guid? WorkflowVersionId { get; init; }

    /// <summary>The draft's row version when activation was requested: an edit afterwards makes the request void.</summary>
    public long? WorkflowVersionRowVersion { get; init; }

    /// <summary>The new e-mail address of an e-mail change, and the address it replaces (the change is void if it moved on).</summary>
    public string? Email { get; init; }

    public string? PreviousEmail { get; init; }

    /// <summary>The reasons the box of <see cref="AuthenticatorOff"/> was ticked for when unticking was asked: it holds against these only.</summary>
    public IReadOnlyList<string>? WaivedFor { get; init; }

    /// <summary>When the box was last changed by hand before the request: a change since then makes the request void.</summary>
    public DateTimeOffset? BoxDecidedAt { get; init; }

    /// <summary>The bank account change of <see cref="SaveBankAccount"/> and <see cref="DeleteBankAccount"/>.</summary>
    public Org.BankAccountChange? BankAccount { get; init; }

    /// <summary>The rule change of <see cref="SodRuleChange"/>.</summary>
    public SodRuleEdit? Sod { get; init; }

    public IReadOnlyList<RoleScopeChange>? Scopes { get; init; }

    public IReadOnlyList<RoleFieldChange>? Fields { get; init; }

    public string? Reason { get; init; }

    /// <summary>
    /// True when a tenant administrator gives a standard role holding permissions they do not hold themselves (CR-210): set by the
    /// server when the change is checked, never by a caller, and written to the event of the assignment.
    /// </summary>
    public bool GrantedUnheld { get; init; }

    /// <summary>The permissions this change adds and removes on a role whose current permissions are <paramref name="current"/>.</summary>
    public (IReadOnlyList<string> Added, IReadOnlyList<string> Removed) PermissionDelta(IReadOnlyCollection<string> current) =>
        Permissions is { } full
            ? (full.Except(current, StringComparer.Ordinal).ToList(), current.Except(full, StringComparer.Ordinal).ToList())
            : ((Added ?? []).Except(current, StringComparer.Ordinal).ToList(), (Removed ?? []).Intersect(current, StringComparer.Ordinal).ToList());

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static AccessChange FromJson(string json) => JsonSerializer.Deserialize<AccessChange>(json, Json) ?? throw new InvalidDataException("empty change");

    /// <summary>The change, or null when the text was not written by these services.</summary>
    public static AccessChange? TryFromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AccessChange>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Subject of the maker-checker request: the role, or the assignment, group or user it changes.</summary>
    public (string Type, Guid Id) Subject() => Kind switch
    {
        EndAssignment => ("iam.user_roles", AssignmentId!.Value),
        EndGroupRole => ("iam.user_group_roles", AssignmentId!.Value),
        AddMember or RemoveMember or AssignGroup => ("iam.user_groups", GroupId!.Value),
        Assign or ChangeUserEmail or AuthenticatorOff => ("iam.users", UserId!.Value),
        SetSetting or ChangeSetting => ("cfg.setting_values", SettingRowId!.Value),
        ActivateWorkflowVersion => ("wf.workflow_versions", WorkflowVersionId!.Value),
        SaveBankAccount or DeleteBankAccount => ("org.company_bank_accounts", BankAccount!.Id),
        SodRuleChange => ("iam.sod_rules", Sod!.RuleId),
        _ => ("iam.roles", RoleId!.Value),
    };
}

/// <summary>
/// One segregation-of-duties rule change as data (slice S1.63c): <c>add</c> a new rule (its id chosen when asked), <c>change</c> the name, description or
/// severity of the version read (<see cref="RowVersion"/>), or <c>end</c> it. The definition is checked again when a held change is approved.
/// </summary>
internal sealed record SodRuleEdit(
    string Operation,
    Guid RuleId,
    string? Code = null,
    IReadOnlyDictionary<string, string>? Name = null,
    IReadOnlyDictionary<string, string>? Description = null,
    string? Severity = null,
    string? Scope = null,
    string? Left = null,
    string? Right = null,
    string? Source = null,
    string? Module = null,
    long? RowVersion = null)
{
    public const string Add = "add";
    public const string Change = "change";
    public const string End = "end";
}

/// <summary>
/// The protected Tenant Admin role (product-owner ruling on R-008, CR-024): through tenant administration it can never
/// lose Manage Roles or Assign Roles, nor the rights that switch the second person for role changes off and decide a waiting change (R-2987: the way out of R-2980 needs both), and it cannot be archived (it can be renamed). A platform Super Admin repairs it
/// with the migrator's <c>tenant admin-role-repair</c>; nobody removes the mandatory permissions.
/// </summary>
internal static class ProtectedRoles
{
    public const string MandatoryPermissionMissing = "errors.tenant_admin.mandatory_permission";
    public const string ProtectedRole = "errors.tenant_admin.protected_role";

    public static string TenantAdmin => ControlPlane.Provisioning.BaselineSeed.Current.AdminRole;

    public static IReadOnlyList<string> Mandatory { get; } =
    [
        Contracts.Access.AccessControlPermissions.ManageRoles, Contracts.Access.AccessControlPermissions.AssignRoles,
        Contracts.Access.AccessControlPermissions.ApproveChanges, Contracts.Settings.SettingsPermissions.Update,
    ];

    public static bool IsProtected(string roleCode) => string.Equals(roleCode, TenantAdmin, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when a new permission list for the role keeps every mandatory permission (always true for other roles).</summary>
    public static bool Keeps(string roleCode, IEnumerable<string> permissions) =>
        !IsProtected(roleCode) || Mandatory.All(m => permissions.Contains(m, StringComparer.Ordinal));
}

/// <summary>Parameterized SQL shared by the access-control services.</summary>
internal static class AccessDb
{
    public const string SystemRoleTenantAdmin = "tenant_admin";

    /// <summary>The customer's company while exactly one exists, archived ones included, else null (R-2981, R-2986: archiving a company never widens a role; the same rule as <see cref="AccessSnapshot.Covers"/>).</summary>
    public const string SoleCompanySql = "(select (array_agg(id))[1] from org.companies having count(*) = 1)";

    /// <summary>The event in the outbox and, in the same transaction, its audit rows (slice S1.07, <see cref="Audit.AuditTrail"/>).</summary>
    public static async Task RaiseAsync(NpgsqlConnection c, NpgsqlTransaction tx, string eventType, string aggregateType, Guid aggregateId, Guid actor, DateTimeOffset now, object payload, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers, published_at)
            values ($1, $2, $3, $4, $5, $6, $7, null)
            """, ct, Guid.CreateVersion7(now), now, eventType, aggregateType, aggregateId,
            new JsonPayload(JsonSerializer.Serialize(payload, JsonOptions)), new JsonPayload(JsonSerializer.Serialize(new { actor }))).ConfigureAwait(false);
        await Audit.AuditTrail.RecordEventAsync(c, tx, eventType, aggregateType, aggregateId, actor, now, payload, ct).ConfigureAwait(false);
    }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    /// <summary>The resource a permission is about: its code without the action.</summary>
    public static string ResourceOf(string permission) => permission.LastIndexOf('.') is > 0 and var dot ? permission[..dot] : permission;

    /// <summary>A role's data scopes per resource (<c>*</c>: every resource without one of its own): kind and definition.</summary>
    public static async Task<Dictionary<string, (string Kind, string Definition)>> RoleScopesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid roleId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, """
            select rds.resource_type, ds.kind, ds.definition::text from iam.role_data_scopes rds join iam.data_scopes ds on ds.id = rds.data_scope_id and ds.is_active where rds.role_id = $1
            """, roleId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var scopes = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            scopes[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
        }

        return scopes;
    }

    /// <summary>A role's field rules (slice S1.84b), without its permissions and scopes: enough to ask how openly it shows a field.</summary>
    public static async Task<RoleRules> RoleFieldRulesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid roleId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select resource_type, field_key, access from iam.field_policies where role_id = $1", roleId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rules = new RoleRules();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rules.Fields[(reader.GetString(0), reader.GetString(1))] = AccessSnapshot.ParseLevel(reader.GetString(2));
        }

        return rules;
    }

    /// <summary>The custom fields any role has a rule for: one role's rule for a field can differ from another's rule for all custom fields (slice S1.84b).</summary>
    public static async Task<ILookup<string, string>> CustomFieldRulesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select distinct resource_type, field_key from iam.field_policies where field_key like 'custom.%'");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var keys = new List<(string Resource, string Key)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            keys.Add((reader.GetString(0), reader.GetString(1)));
        }

        return keys.ToLookup(k => k.Resource, k => k.Key, StringComparer.Ordinal);
    }

    /// <summary>
    /// The one rule for "a powerful role" (Q10; G28, R-3450): it holds a (not retired) sensitive permission beyond what the shipped role Employee gives with the same reach. The measure is written on the
    /// permission by <see cref="AccessSetup"/> from the shipped role, never read from the customer's own version of it: a right that is not in it is powerful whatever reach the role has, because
    /// not every right is about records. <paramref name="role"/> is an expression of the role's id.
    /// </summary>
    public static string PowerfulSql(string role) => $"""
        exists (select 1 from iam.role_permissions pw_rp join iam.permissions pw_p on pw_p.id = pw_rp.permission_id and pw_p.retired_at is null and pw_p.is_sensitive
                where pw_rp.role_id = {role} and case pw_p.everyday_scope when 'all' then false when 'own' then
                    coalesce((select pw_s.kind from iam.role_data_scopes pw_rs join iam.data_scopes pw_s on pw_s.id = pw_rs.data_scope_id and pw_s.is_active
                              where pw_rs.role_id = pw_rp.role_id and pw_rs.resource_type in (regexp_replace(pw_p.code, '[.][^.]+$', ''), '*') order by pw_rs.resource_type = '*' limit 1), '') <> 'own'
                    else true end)
        """;

    /// <summary>Whether the role is a powerful one (<see cref="PowerfulSql"/>).</summary>
    public static async Task<bool> IsPowerfulRoleAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool>(c, tx, "select " + PowerfulSql("$1"), ct, roleId).ConfigureAwait(false);

    public static async Task<List<string>> RolePermissionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, """
            select p.code from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
            where rp.role_id = $1 order by p.code
            """, roleId);
        return await TextsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>The role row, locked for the change; null when it does not exist or is archived.</summary>
    public static async Task<(string Code, long RowVersion)?> LockRoleAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select code, row_version from iam.roles where id = $1 and not is_deleted for update", roleId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? (reader.GetString(0), reader.GetInt64(1)) : null;
    }

    /// <summary>Marks the role changed by a person: <c>migrate</c> then leaves it alone (ruling Q8, CR-020).</summary>
    public static Task TouchRoleAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, Guid actor, DateTimeOffset now, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "update iam.roles set updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1", ct, roleId, now, actor);

    /// <summary>The customer-wide effective value of a yes/no setting (settings resolver, slice S1.09a).</summary>
    public static async Task<bool> SettingOnAsync(NpgsqlConnection c, NpgsqlTransaction tx, string key, CancellationToken ct) =>
        (await Settings.SettingsStore.ResolveAsync(c, tx, [key], null, null, default, ct).ConfigureAwait(false)).TryGetValue(key, out var r)
        && r.Value.ValueKind == System.Text.Json.JsonValueKind.True;

    /// <summary>The customer-wide effective value of a whole-number setting; <paramref name="fallback"/> when unknown or not above 0.</summary>
    public static async Task<int> SettingIntAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string key, int fallback, CancellationToken ct) =>
        (await Settings.SettingsStore.ResolveAsync(c, tx, [key], null, null, default, ct).ConfigureAwait(false)).TryGetValue(key, out var r)
        && r.Value.ValueKind == System.Text.Json.JsonValueKind.Number && r.Value.TryGetInt32(out var value) && value > 0 ? value : fallback;

    public static async Task<List<string>> TextsAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var list = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    public static async Task<List<Guid>> IdsAsync(NpgsqlCommand command, CancellationToken ct)
    {
        var list = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(reader.GetGuid(0));
        }

        return list;
    }
}
