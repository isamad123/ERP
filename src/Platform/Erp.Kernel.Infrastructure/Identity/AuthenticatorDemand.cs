using System.Text.Json;
using Erp.Kernel.Domain.Settings;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>What the customer's settings start the box "needs an authenticator app" with (G28, R-3451): ticked for everybody, and for whoever holds a powerful role; each with the time it was set, null when as shipped.</summary>
internal sealed record AuthenticatorStart(bool Everybody, DateTimeOffset? EverybodySince, bool Powerful, DateTimeOffset? PowerfulSince)
{
    private static readonly string[] Keys = [IdentitySettings.MfaRequired, IdentitySettings.MfaRequiredForPrivileged];

    public static async Task<AuthenticatorStart> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var definitions = await SettingsStore.DefinitionsAsync(connection, transaction, Keys, cancellationToken).ConfigureAwait(false);
        var stored = (await SettingsStore.ValuesAsync(connection, transaction, Keys, null, [], null, cancellationToken).ConfigureAwait(false)).ToLookup(v => v.Key, v => v.Value, StringComparer.Ordinal);
        return Of(definitions[IdentitySettings.MfaRequired].Definition, stored[IdentitySettings.MfaRequired], definitions[IdentitySettings.MfaRequiredForPrivileged].Definition, stored[IdentitySettings.MfaRequiredForPrivileged]);
    }

    public static AuthenticatorStart Of(SettingDefinition everybody, IEnumerable<StoredSettingValue> everybodyValues, SettingDefinition powerful, IEnumerable<StoredSettingValue> powerfulValues)
    {
        var (all, allSince) = Value(everybody, everybodyValues);
        var (role, roleSince) = Value(powerful, powerfulValues);
        return new AuthenticatorStart(all, allSince, role, roleSince);
    }

    /// <summary>The customer's valid value, else a pack's, else the shipped one. A stored value the setting no longer accepts is skipped (S1.05 review finding 10).</summary>
    private static (bool On, DateTimeOffset? Since) Value(SettingDefinition definition, IEnumerable<StoredSettingValue> values)
    {
        var valid = values.Where(v => v.Layer is SettingLayers.Tenant or SettingLayers.Pack && definition.Validation.Problem(definition.DataType, v.Value) is null).ToList();
        var stored = valid.Find(v => v.Layer == SettingLayers.Tenant) ?? valid.Find(v => v.Layer == SettingLayers.Pack);
        return ((stored?.Value ?? definition.Default).ValueKind == JsonValueKind.True, stored?.UpdatedAt);
    }
}

/// <summary>
/// Whether one person needs an authenticator app, and why (G28). <see cref="ByHand"/>: an administrator ticked the box. <see cref="Everybody"/> and <see cref="Roles"/>: the reasons of the start value that
/// tick it now; <see cref="Reasons"/> all of them, those it was unticked against included. <see cref="Since"/>: the start of the time to set the app up, null when only a shipped value asks it.
/// </summary>
internal sealed record AuthenticatorState(
    Guid UserId, bool Required, DateTimeOffset? Since, bool ByHand, bool Unticked, DateTimeOffset? DecidedAt, bool Everybody, IReadOnlyList<Guid> Roles, IReadOnlyList<string> Reasons, bool HoldsPowerfulRole);

/// <summary>
/// The one place that works out the box "needs an authenticator app" of each user (G28, CR-243, R-3451, R-3452), for the sign-in, the user console, the security page and the upgrade. A box nobody touched follows
/// the start value: the customer asks everybody, a role asks it, or the person holds a powerful role, whatever way the role came. A box ticked by hand stands by itself. An unticked one holds against
/// the reasons it was unticked for; any other reason ticks it again.
/// </summary>
internal static class AuthenticatorDemand
{
    public const string EverybodyReason = "everybody";
    public const string RolePrefix = "role:";

    /// <summary>
    /// The common table expression <c>demand</c> (user_id, required, since, by_hand, unticked, decided_at, everybody, roles, reasons, powerful) of the users in <c>people(id)</c>, which the caller puts before it.
    /// Parameters: <c>$1</c> today, <c>$2</c> to <c>$5</c> the start values (<see cref="Values"/>).
    /// </summary>
    public static readonly string Cte = $"""
        held as (
            select ur.user_id, ur.role_id, ur.created_at from people x join iam.user_roles ur on ur.user_id = x.id
            where ur.valid_from <= $1::date and (ur.valid_to is null or ur.valid_to > $1::date)
            union all
            select m.user_id, gr.role_id, gr.created_at from people x join iam.user_group_members m on m.user_id = x.id
            join iam.user_groups g on g.id = m.group_id and not g.is_deleted and g.is_active
            join iam.user_group_roles gr on gr.group_id = g.id
            where gr.valid_from <= $1::date and (gr.valid_to is null or gr.valid_to > $1::date)
        ), given as (
            select h.user_id, h.role_id, min(h.created_at) as since from held h join iam.roles r on r.id = h.role_id and not r.is_deleted and r.is_active group by h.user_id, h.role_id
        ), kinds as materialized (
            select r.id as role_id, {AccessDb.PowerfulSql("r.id")} as powerful, sv.updated_at as asked_since
            from iam.roles r left join cfg.setting_values sv on sv.setting_key = 'iam.mfa.required' and sv.layer = 'role' and sv.scope_id = r.id and sv.value = 'true'::jsonb
            where r.id in (select role_id from given)
        ), reasons as (
            select x.id as user_id, '{EverybodyReason}' as reason, null::uuid as role_id, $3::timestamptz as since from people x where $2::boolean
            union all
            select a.user_id, '{RolePrefix}' || a.role_id, a.role_id,
                   least(case when k.asked_since is not null then greatest(a.since, k.asked_since) end, case when k.powerful and $4::boolean then greatest(a.since, $5::timestamptz) end)
            from given a join kinds k on k.role_id = a.role_id
            where k.asked_since is not null or (k.powerful and $4::boolean)
        ), demand as (
            select u.id as user_id, coalesce(u.mfa_required, false) or coalesce(s.any_open, false) as required,
                   least(case when u.mfa_required then u.mfa_decided_at end, s.since) as since,
                   coalesce(u.mfa_required, false) as by_hand, u.mfa_waived_for is not null as unticked, u.mfa_decided_at as decided_at,
                   coalesce(s.everybody, false) as everybody, coalesce(s.roles, array[]::uuid[]) as roles, coalesce(s.reasons, array[]::text[]) as reasons,
                   exists (select 1 from given a join kinds k on k.role_id = a.role_id where a.user_id = u.id and k.powerful) as powerful
            from people x join iam.users u on u.id = x.id
            left join lateral (
                select bool_or(o.open) as any_open, min(o.since) filter (where o.open) as since, bool_or(o.open and o.role_id is null) as everybody,
                       array_agg(o.role_id order by o.role_id) filter (where o.open and o.role_id is not null) as roles, array_agg(o.reason order by o.reason) as reasons
                from (select r.*, not (r.reason = any(coalesce(u.mfa_waived_for, array[]::text[]))) as open from reasons r where r.user_id = u.id) o
            ) s on true
        )
        """;

    /// <summary>The values of <c>$1</c> to <c>$5</c> of <see cref="Cte"/>.</summary>
    public static object?[] Values(AuthenticatorStart start, DateOnly today) => [today, start.Everybody, start.EverybodySince, start.Powerful, start.PowerfulSince];

    public static async Task<IReadOnlyDictionary<Guid, AuthenticatorState>> OfAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyCollection<Guid> users, AuthenticatorStart start, DateOnly today, CancellationToken cancellationToken)
    {
        await using var command = IdentityDb.Command(connection, transaction, $"""
            with people as (select unnest($6::uuid[]) as id), {Cte}
            select user_id, required, since, by_hand, unticked, decided_at, everybody, roles, reasons, powerful from demand
            """, [.. Values(start, today), users.ToArray()]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var states = new Dictionary<Guid, AuthenticatorState>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetGuid(0);
            states[id] = new AuthenticatorState(id, reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.GetBoolean(6), reader.GetFieldValue<Guid[]>(7), reader.GetFieldValue<string[]>(8), reader.GetBoolean(9));
        }

        return states;
    }

    /// <summary>One person's state with the customer's settings read as well; null for an unknown user.</summary>
    public static async Task<AuthenticatorState?> OfAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid user, DateOnly today, CancellationToken cancellationToken) =>
        (await OfAsync(connection, transaction, [user], await AuthenticatorStart.ReadAsync(connection, transaction, cancellationToken).ConfigureAwait(false), today, cancellationToken).ConfigureAwait(false)).GetValueOrDefault(user);
}
