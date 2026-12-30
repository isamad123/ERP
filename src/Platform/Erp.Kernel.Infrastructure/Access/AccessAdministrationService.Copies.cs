using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The administrator's own copy of a ready-made role (G26, B113; ruled by the product owner in R-3416; R-3927 to R-3930; FR-ADM-ROL-02, FR-KRN-IAM-11). A tenant administrator of all companies, who holds no
/// right of a business module, may have a copy of a role shipped with the product that opens the same or less, make such a copy narrower, and give it to other people while it holds no more than the ready-made
/// role. Making it and showing less of its fields or records always waits for a second person. <b>Everything that could widen is still judged by what the person holds themselves</b>
/// (CR-210, R-2290, R-2600): one comparison, <see cref="NoWider"/>, decides at the request, again at the approval, and again each time the copy is given.
/// </summary>
public sealed partial class AccessAdministrationService
{
    public const string CopySourceChanged = "errors.role.copy_source_changed";

    /// <summary>Everything a role gives: its permissions with their data scopes, and its field rules.</summary>
    private sealed record RoleContent(IReadOnlyList<string> Permissions, RoleGives Gives);

    private static async Task<RoleContent> ContentAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid role, CancellationToken ct) =>
        new(await AccessDb.RolePermissionsAsync(c, tx, role, ct).ConfigureAwait(false), await GivesAsync(c, tx, role, ct).ConfigureAwait(false));

    /// <summary>
    /// Whether <paramref name="narrow"/> opens nothing that <paramref name="wide"/> does not, whoever holds it and for whatever company: each permission is in the other, over the same records or fewer, with every
    /// field shown at most as openly. A rule of one role that the other lacks is compared too, also where it reaches no field today: a field of a later version, or a class an administrator raises, must not be shown more openly either.
    /// Anything not provable is "wider".
    /// </summary>
    private bool NoWider(RoleContent narrow, RoleContent wide)
    {
        var held = wide.Permissions.ToHashSet(StringComparer.Ordinal);
        foreach (var permission in narrow.Permissions)
        {
            var resource = AccessDb.ResourceOf(permission);
            if (!held.Contains(permission) || !ScopeRule.Within(Rule(ScopeOf(permission, narrow.Gives.Scopes)), Rule(ScopeOf(permission, wide.Gives.Scopes)))
                || FieldsShown(resource, narrow.Gives.Rules, narrow.Gives.CustomKeys).Any(f => f.Level > wide.Gives.Rules.FieldLevel(resource, f.Field)))
            {
                return false;
            }
        }

        return narrow.Gives.Rules.Fields.Keys.Union(wide.Gives.Rules.Fields.Keys).Where(k => FieldRuleKeys.Exists(resources, k.Resource, k.Field))
            .All(k => LevelOf(narrow.Gives.Rules, k.Resource, k.Field) <= LevelOf(wide.Gives.Rules, k.Resource, k.Field));
    }

    private static ScopeRule? Rule((string Kind, string Definition)? scope) => scope is { } s ? ScopeRule.Parse(s.Kind, s.Definition) : null;

    private FieldAccessLevel LevelOf(RoleRules rules, string resource, string key) =>
        key.StartsWith(RoleRules.ClassPrefix, StringComparison.Ordinal) ? rules.ClassLevel(resource, key[RoleRules.ClassPrefix.Length..])
            : resources.Find(resource)?.Fields.Find(key) is { } field ? rules.FieldLevel(resource, field)
            : rules.FieldLevel(resource, key, FieldClassOverlay.Current?.ClassOf(resource, key));

    /// <summary>
    /// The ready-made role behind a role: itself when it is shipped, else the one it was copied from; null for a role a customer or a pack made, an archived one, and the protected Tenant Admin role (R-3930: a copy of it
    /// would be a way round its protection).
    /// </summary>
    private static async Task<Guid?> ReadyMadeOfAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid role, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, """
            select b.id, b.code from iam.roles r
            join iam.roles b on b.source = 'module' and b.is_active and not b.is_deleted and (b.id = r.id or (r.source = 'tenant' and lower(b.baseline_code) = lower(r.baseline_code)))
            where r.id = $1 and r.is_active and not r.is_deleted order by b.id = r.id desc, b.created_at, b.id limit 1
            """, role);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) && !ProtectedRoles.IsProtected(reader.GetString(1)) ? reader.GetGuid(0) : null;
    }

    /// <summary>A shipped role, or a copy that holds no more than the shipped role it was made from, as both stand now (R-3929).</summary>
    private async Task<bool> WithinReadyMadeAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid role, CancellationToken ct) =>
        await ReadyMadeOfAsync(c, tx, role, ct).ConfigureAwait(false) is { } readyMade
        && (readyMade == role || NoWider(await ContentAsync(c, tx, role, ct).ConfigureAwait(false), await ContentAsync(c, tx, readyMade, ct).ConfigureAwait(false)));

    /// <summary>Whether the person holds the protected Tenant Admin role today, directly or through a group, for the company (null: for all companies). Somebody who left, or whose account is closed, does not count.</summary>
    private async Task<bool> IsAdministratorAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid person, Guid? company, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool>(c, tx, $"""
            select exists (
                select 1 from (
                    select ur.role_id, ur.company_id from iam.user_roles ur
                    where ur.user_id = $1 and ur.valid_from <= $3 and (ur.valid_to is null or ur.valid_to > $3)
                    union all
                    select gr.role_id, gr.company_id from iam.user_group_roles gr
                    join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                    join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = $1
                    where gr.valid_from <= $3 and (gr.valid_to is null or gr.valid_to > $3)
                ) mine
                join iam.roles r on r.id = mine.role_id and lower(r.code) = lower($4) and r.is_active and not r.is_deleted
                where (mine.company_id is null or mine.company_id = coalesce($2::uuid, {AccessDb.SoleCompanySql}))
                  and exists (select 1 from iam.users u where u.id = $1 and u.status = 'active' and not u.is_deleted and {AccountEnd.OpenSql("u", "$5")}))
            """, ct, person, company, Today(clock.UtcNow), ProtectedRoles.TenantAdmin, await AccountEnd.TodayAsync(c, tx, clock.UtcNow, ct).ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>
    /// What an administrator may do to a role without holding what it gives (R-3927, R-3928): have a copy of one that is no wider than a ready-made role, and show less of a copy than the copy shows now. A copy is compared with
    /// itself, so what was taken away comes back only through somebody who holds it, or through a new copy.
    /// </summary>
    private async Task<bool> AdministratorMayNarrowAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid person, CancellationToken ct)
    {
        if (!await IsAdministratorAsync(c, tx, person, null, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (change.Kind == AccessChange.CopyRole)
        {
            return await WithinReadyMadeAsync(c, tx, change.SourceRoleId!.Value, ct).ConfigureAwait(false);
        }

        var role = change.RoleId!.Value;
        if (await ReadyMadeOfAsync(c, tx, role, ct).ConfigureAwait(false) is not { } readyMade || readyMade == role)
        {
            return false; // the ready-made role itself, and every other role, is changed by somebody who holds what it gives
        }

        var before = await ContentAsync(c, tx, role, ct).ConfigureAwait(false);
        return NoWider(await AfterAsync(c, tx, before, change, ct).ConfigureAwait(false), before);
    }

    /// <summary>The role as the change would leave it.</summary>
    private static async Task<RoleContent> AfterAsync(NpgsqlConnection c, NpgsqlTransaction tx, RoleContent before, AccessChange change, CancellationToken ct)
    {
        var scopes = new Dictionary<string, (string Kind, string Definition)>(before.Gives.Scopes, StringComparer.Ordinal);
        await ApplyScopesToAsync(c, tx, scopes, change.Scopes ?? [], ct).ConfigureAwait(false);
        var (added, removed) = change.Kind == AccessChange.SetPermissions ? change.PermissionDelta(before.Permissions) : ([], []);
        return new RoleContent([.. before.Permissions.Except(removed, StringComparer.Ordinal).Union(added, StringComparer.Ordinal)],
            new RoleGives(scopes, After(before.Gives.Rules, change.Fields ?? []), before.Gives.CustomKeys));
    }

    /// <summary>The field rules of a role after these changes.</summary>
    private static RoleRules After(RoleRules before, IReadOnlyList<RoleFieldChange> changes)
    {
        var after = new RoleRules();
        foreach (var (key, level) in before.Fields)
        {
            after.Fields[key] = level;
        }

        foreach (var field in changes)
        {
            if (field.Access is { } level)
            {
                after.Fields[(field.Resource, field.Field)] = AccessSnapshot.ParseLevel(level);
            }
            else
            {
                after.Fields.Remove((field.Resource, field.Field));
            }
        }

        return after;
    }

    /// <summary>The data scopes of a role after these changes.</summary>
    private static async Task ApplyScopesToAsync(NpgsqlConnection c, NpgsqlTransaction tx, Dictionary<string, (string Kind, string Definition)> scopes, IReadOnlyList<RoleScopeChange> changes, CancellationToken ct)
    {
        foreach (var scope in changes)
        {
            if (scope.DataScopeId is not { } id)
            {
                scopes.Remove(scope.Resource); // the resource then follows the role's scope for every resource, if it has one
                continue;
            }

            await using var command = IdentityDb.Command(c, tx, "select kind, definition::text from iam.data_scopes where id = $1", id);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes[scope.Resource] = (reader.GetString(0), reader.GetString(1));
            }
        }
    }

    /// <summary>Whether the caller, or the person who asked, holds what a role gives and so may make another one like it.</summary>
    private async Task<bool> MayCopyAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid source, AccessSnapshot? asker, CancellationToken ct) =>
        await CoversAsync(asker, await AccessDb.RolePermissionsAsync(c, tx, source, ct).ConfigureAwait(false), await GivesAsync(c, tx, source, ct).ConfigureAwait(false), null, ct).ConfigureAwait(false);

    /// <summary>A held copy is still what was asked for: a free code, a name, and the role to copy as it was when the approver's list was asked for.</summary>
    private static async Task<AccessResult?> ValidateCopyAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        if (change is not { RoleId: not null, SourceRoleId: { } source, RoleCode: { } code, RoleName: { } name })
        {
            return AccessResult.Invalid(InvalidRequest);
        }

        if (!CodePattern().IsMatch(code) || !HasText(name))
        {
            return AccessResult.Invalid(HasText(name) ? CodeInvalid : NameRequired);
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.roles where lower(code) = lower($1) and not is_deleted)", ct, code).ConfigureAwait(false))
        {
            return AccessResult.Conflict(Duplicate);
        }

        var version = await IdentityDb.ScalarAsync<long?>(c, tx, "select row_version from iam.roles where id = $1 and not is_deleted for share", ct, source).ConfigureAwait(false);
        return version is null ? AccessResult.Invalid(CopySourceNotFound) : version != change.SourceRowVersion ? AccessResult.Conflict(CopySourceChanged) : null;
    }

    /// <summary>Writes a new role: empty, or with everything the source gives now. A field rule for a field that is gone does not travel (R-2681).</summary>
    private async Task<AccessResult> InsertRoleAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, string code, IReadOnlyDictionary<string, string> name, IReadOnlyDictionary<string, string>? description, Guid? source, bool unheld,
        DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var copied = source is { } s ? await AccessDb.RolePermissionsAsync(c, tx, s, ct).ConfigureAwait(false) : [];
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.roles (id, code, name_i18n, description_i18n, source, baseline_code, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'tenant', (select baseline_code from iam.roles where id = $5), $6, $7, $6, $7)
            """, ct, id, code, Json(name), description is null ? null : Json(description), source, now, by).ConfigureAwait(false);
        if (source is { } from)
        {
            await IdentityDb.ExecuteAsync(c, tx, "insert into iam.role_permissions (role_id, permission_id) select $1, permission_id from iam.role_permissions where role_id = $2", ct, id, from).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, tx, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, resource_type, data_scope_id from iam.role_data_scopes where role_id = $2", ct, id, from).ConfigureAwait(false);
            var rules = await AccessDb.RoleFieldRulesAsync(c, tx, from, ct).ConfigureAwait(false);
            foreach (var ((resource, field), level) in rules.Fields.Where(r => FieldRuleKeys.Exists(resources, r.Key.Resource, r.Key.Field)))
            {
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                    """, ct, Guid.CreateVersion7(now), id, resource, field, AccessSnapshot.LevelText(level), now, by).ConfigureAwait(false);
            }
        }

        await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleCreated, "iam.role", id, by, now, new { code, copied_from = source, permissions = copied.Count, granted_unheld = unheld }, ct).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    /// <summary>What the caller may do with the role, said before anything is typed (R-3416): <see cref="RoleLimits"/>.</summary>
    private async Task<RoleLimits> LimitsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid role, CancellationToken ct)
    {
        if (await MayCopyAsync(c, tx, role, null, ct).ConfigureAwait(false))
        {
            return new RoleLimits(true, "yes", false);
        }

        var administrator = await IsAdministratorAsync(c, tx, actor.UserId, null, ct).ConfigureAwait(false);
        return new RoleLimits(false, administrator && await WithinReadyMadeAsync(c, tx, role, ct).ConfigureAwait(false) ? "asks" : "no",
            administrator && await ReadyMadeOfAsync(c, tx, role, ct).ConfigureAwait(false) is { } readyMade && readyMade != role);
    }
}
