using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Domain.Settings;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Settings;

/// <summary>
/// Effective settings and flags for the customer of the request, from the host's cache (slice S1.09a build items 2, 4, 5;
/// FR-KRN-SET-02, FR-KRN-SET-05, FR-KRN-SET-06). The context is the server's: the signed-in caller (or an explicit user
/// given by service code) and the company in hand. Role values count for the roles the user holds today whose assignment
/// covers that company; flag overrides by group count for the user's active groups. Reading roles and groups costs one
/// query, only for settings that allow the role layer or flags that have group overrides.
/// </summary>
public sealed class SettingsService(
    ITenantContext tenant,
    ITenantConnectionProvider connections,
    ICurrentActor actor,
    IClock clock,
    SettingsCache cache,
    ILicensedFeatures licensed) : ISettings, IFeatureFlags, ISettingChanges
{
    /// <summary>
    /// The effective value of a key for a company as it stood at <paramref name="at"/> (slice S1.64c, review M1, R-989). Each pack, tenant and company value is rebuilt from
    /// the history: the newest change at or before the time gives its new value (none when it was reset), else the oldest change after it gives its old value, else the
    /// value stored now (never changed). The values then go through the live resolution rule with the company's country-pack default.
    /// </summary>
    public async Task<JsonElement?> ValueAtAsync(string key, Guid? companyId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Definitions.TryGetValue(key, out var row))
        {
            return null;
        }

        var stored = new List<StoredSettingValue>();
        await using (var c = await IdentityDb.OpenAsync(connections.DataSource, cancellationToken).ConfigureAwait(false))
        await using (var command = IdentityDb.Command(c, null, """
            with layers as (
                select layer, scope_id from cfg.setting_values
                where setting_key = $1 and (layer in ('pack', 'tenant') or (layer = 'company' and scope_id = $2))
                union
                select layer, scope_id from cfg.setting_value_history
                where setting_key = $1 and (layer in ('pack', 'tenant') or (layer = 'company' and scope_id = $2)))
            select l.layer, l.scope_id, cur.value::text, b.found, b.new_value::text, a.found, a.old_value::text
            from layers l
            left join lateral (select v.value from cfg.setting_values v
                               where v.setting_key = $1 and v.layer = l.layer and v.scope_id is not distinct from l.scope_id) cur on true
            left join lateral (select true as found, h.new_value from cfg.setting_value_history h
                               where h.setting_key = $1 and h.layer = l.layer and h.scope_id is not distinct from l.scope_id and h.created_at <= $3
                               order by h.created_at desc, h.id desc limit 1) b on true
            left join lateral (select true as found, h.old_value from cfg.setting_value_history h
                               where h.setting_key = $1 and h.layer = l.layer and h.scope_id is not distinct from l.scope_id and h.created_at > $3
                               order by h.created_at, h.id limit 1) a on true
            """, key, (object?)companyId ?? DBNull.Value, at.UtcDateTime))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
                var value = !reader.IsDBNull(3) ? Text(4) : !reader.IsDBNull(5) ? Text(6) : Text(2);
                if (value is not null)
                {
                    stored.Add(new StoredSettingValue(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), SettingsStore.Json(value), null, null));
                }
            }
        }

        var country = companyId is { } company && CountryPackDefaults.Keys.Contains(key)
            ? await CountryAsync(company, cancellationToken).ConfigureAwait(false)
            : null;
        return SettingResolution.Resolve(row.Definition, CountryPackDefaults.With(stored, country, key)).Value;
    }

    public async Task<IReadOnlyList<DateTimeOffset>> ChangeTimesAsync(string key, Guid? companyId, DateTimeOffset after, DateTimeOffset until, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var times = new List<DateTimeOffset>();
        await using var c = await IdentityDb.OpenAsync(connections.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, """
            select distinct created_at from cfg.setting_value_history
            where setting_key = $1 and (layer in ('pack', 'tenant') or (layer = 'company' and scope_id = $2)) and created_at > $3 and created_at <= $4
            order by created_at
            """, key, (object?)companyId ?? DBNull.Value, after.UtcDateTime, until.UtcDateTime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            times.Add(reader.GetFieldValue<DateTimeOffset>(0));
        }

        return times;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string?> _countries = new();

    public Task<EffectiveSetting> GetAsync(string key, Guid? companyId, CancellationToken cancellationToken) =>
        GetAsync(key, new SettingContext(companyId, actor.UserId), cancellationToken);

    public async Task<EffectiveSetting> GetAsync(string key, SettingContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (_, resolved) = await ResolveAsync(key, context.CompanyId, context.UserId, null, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Setting {key} is not registered.");
        return new EffectiveSetting(key, resolved.Value, resolved.Layer, resolved.ScopeId);
    }

    public async Task<bool> IsOnAsync(string key, Guid? companyId, CancellationToken cancellationToken) =>
        (await FlagAsync(key, companyId, actor.UserId, cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Flag {key} is not registered.")).Resolved.Enabled;

    /// <summary>The current snapshot of the customer's settings and flags.</summary>
    public Task<SettingsSnapshot> SnapshotAsync(CancellationToken cancellationToken) =>
        cache.GetAsync(tenant.TenantCode, connections.DataSource, cancellationToken);

    /// <summary>Drops this host's snapshot after a change, so the change is in force here at once.</summary>
    public void Invalidate() => cache.Invalidate(tenant.TenantCode);

    /// <summary>
    /// Resolves a setting for a context; <paramref name="roleId"/> names one role for the layered view of that role (instead of
    /// the user's roles). Null when the key is unknown.
    /// </summary>
    public async Task<(SettingRow Row, ResolvedSetting Resolved)?> ResolveAsync(string key, Guid? companyId, Guid? userId, Guid? roleId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Definitions.TryGetValue(key, out var row))
        {
            return null;
        }

        IReadOnlyCollection<Guid> roles = roleId is { } one ? [one]
            : userId is { } u && row.RoleRule is not null
                ? await RolesAsync(u, companyId, cancellationToken).ConfigureAwait(false)
                : [];
        var values = snapshot.Values[key].Where(v => v.Value.Layer switch
        {
            SettingLayers.Company => companyId is not null && v.Value.ScopeId == companyId,
            SettingLayers.Role => v.Value.ScopeId is { } r && roles.Contains(r),
            _ => true,
        }).ToList();
        // The user's value (one query per user per snapshot); one stored at a layer the setting no longer allows is shown as ignored.
        if (userId is { } user)
        {
            values.AddRange((await cache.UserValuesAsync(snapshot, connections.DataSource, user, cancellationToken).ConfigureAwait(false))[key]);
        }

        // The company's country-pack default is the pack layer (S1.09a review finding 1, CR-061), as numbering reads it.
        var country = companyId is { } company && CountryPackDefaults.Keys.Contains(key)
            ? await CountryAsync(company, cancellationToken).ConfigureAwait(false)
            : null;
        return (row, SettingResolution.Resolve(row.Definition, CountryPackDefaults.With(values.Select(v => v.Value), country, key)));
    }

    /// <summary>A flag's state for a context (ruling Q14); null when the key is unknown.</summary>
    public async Task<(FlagRow Row, ResolvedFlag Resolved, bool Licensed)?> FlagAsync(string key, Guid? companyId, Guid? userId, CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Flags.TryGetValue(key, out var row))
        {
            return null;
        }

        var isLicensed = row.EntitlementKey is not { } feature || await licensed.IsLicensedAsync(feature, cancellationToken).ConfigureAwait(false);
        var overrides = snapshot.Overrides[key].ToList();
        Guid[] groups = userId is { } user && overrides.Exists(o => o.Override.Layer == FlagResolution.UserGroup)
            ? await GroupsAsync(user, cancellationToken).ConfigureAwait(false)
            : [];
        var applying = overrides.Select(o => o.Override).Where(o => o.Layer switch
        {
            FlagResolution.Company => companyId is not null && o.ScopeId == companyId,
            FlagResolution.UserGroup => o.ScopeId is { } g && groups.Contains(g),
            _ => true,
        });
        return (row, FlagResolution.Resolve(row.DefaultEnabled, isLicensed, applying), isLicensed);
    }

    /// <summary>The company's country, read once per request (this service is scoped) so a changed country is seen at once.</summary>
    private async Task<string?> CountryAsync(Guid companyId, CancellationToken ct)
    {
        if (_countries.TryGetValue(companyId, out var known))
        {
            return known;
        }

        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        return _countries.GetOrAdd(companyId, await CountryPackDefaults.CountryAsync(c, null, companyId, ct).ConfigureAwait(false));
    }

    private async Task<Guid[]> RolesAsync(Guid userId, Guid? companyId, CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        return await SettingsStore.RoleIdsAsync(c, null, userId, companyId, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), ct).ConfigureAwait(false);
    }

    private async Task<Guid[]> GroupsAsync(Guid userId, CancellationToken ct)
    {
        await using var c = await IdentityDb.OpenAsync(connections.DataSource, ct).ConfigureAwait(false);
        return await SettingsStore.GroupIdsAsync(c, null, userId, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Licensed features of the request (FR-KRN-ENT-03; slice S1.09b replaces the S1.09a reading of meta.local_entitlement): the
/// claims of the entitlement in force, bound with the customer by tenant resolution. No database read.
/// </summary>
public sealed class EntitlementFeatures(ICurrentLicence licence) : ILicensedFeatures
{
    public Task<bool> IsLicensedAsync(string featureKey, CancellationToken cancellationToken) => Task.FromResult(licence.Licence.IsLicensed(featureKey));
}
