using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// What the upgrade did about the box "needs an authenticator app" (G28, R-3453), so that nobody's demand disappears without a word: how many boxes are ticked, how many of them because a setting asked it of that one person,
/// how many people were asked only because the role Employee counted as a powerful one, and how many of those keep an app they set up. Named by <c>migrate</c>, once.
/// </summary>
public sealed record AuthenticatorUpgrade(int Ticked, int TickedFromSetting, int NoLongerAsked, int NoLongerAskedWithApp)
{
    private const string People = "people as (select id from iam.users where not is_deleted and not is_system and status in ('invited', 'active', 'locked'))";

    /// <summary>Asked before the rights are registered: the first run that knows the everyday rights compares what was asked of people before and after.</summary>
    internal static async Task<Measure> BeforeAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        var first = await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.permissions) and not exists (select 1 from iam.permissions where everyday_scope is not null)", ct).ConfigureAwait(false);
        return new Measure(first ? await AskedAsync(c, tx, now, ct).ConfigureAwait(false) : null);
    }

    private static async Task<IReadOnlyList<Guid>> AskedAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, CancellationToken ct)
    {
        var start = await AuthenticatorStart.ReadAsync(c, tx, ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, $"with {People}, {AuthenticatorDemand.Cte} select user_id from demand where required",
            AuthenticatorDemand.Values(start, DateOnly.FromDateTime(now.UtcDateTime)));
        return await AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
    }

    internal sealed class Measure(IReadOnlyList<Guid>? before)
    {
        /// <summary>Turns the setting's values for single users into boxes and compares; null when this run changed nothing.</summary>
        public async Task<AuthenticatorUpgrade?> AfterAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, CancellationToken ct)
        {
            var system = BaselineSeed.SystemUserId;
            var values = new List<(Guid User, bool Ticked, DateTimeOffset Since)>();
            await using (var command = IdentityDb.Command(c, tx, """
                select v.scope_id, v.value = 'true'::jsonb and u.id is not null, v.updated_at from cfg.setting_values v
                left join iam.users u on u.id = v.scope_id and not u.is_deleted and not u.is_system
                where v.setting_key = $1 and v.layer = 'user' and v.scope_id is not null order by v.scope_id
                """, KernelSettingKeys.IamMfaRequired))
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    values.Add((reader.GetGuid(0), reader.GetBoolean(1), reader.GetFieldValue<DateTimeOffset>(2)));
                }
            }

            const string reason = "The value of the setting for one user became the box of the user.";
            foreach (var (user, ticked, since) in values)
            {
                if (ticked)
                {
                    await IdentityDb.ExecuteAsync(c, tx, """
                        update iam.users set mfa_required = true, mfa_waived_for = null, mfa_decided_at = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1
                        """, ct, user, since, now, system).ConfigureAwait(false);
                    await IdentityDb.RaiseAsync(c, tx, IdentityEvents.MfaDemandSet, user, system, now, new { mfa_required = true, reason }, ct).ConfigureAwait(false);
                }

                await Settings.SettingWrites.ApplyAsync(c, tx, KernelSettingKeys.IamMfaRequired, "user", user, null, reason, null, null, now, system, ct).ConfigureAwait(false);
            }

            var fromSetting = values.Count(v => v.Ticked);
            if (before is null || await IdentityDb.ScalarAsync<bool>(c, tx, "select not exists (select 1 from iam.permissions where everyday_scope is not null)", ct).ConfigureAwait(false))
            {
                return fromSetting == 0 ? null : new AuthenticatorUpgrade(fromSetting, fromSetting, 0, 0);
            }

            var after = await AskedAsync(c, tx, now, ct).ConfigureAwait(false);
            var released = before.Except(after).ToArray();
            var withApp = await IdentityDb.ScalarAsync<long>(c, tx, "select count(distinct user_id) from iam.mfa_devices where status = 'active' and user_id = any($1)", ct, (object)released).ConfigureAwait(false);
            return after.Count == 0 && released.Length == 0 ? null : new AuthenticatorUpgrade(after.Count, fromSetting, released.Length, (int)withApp);
        }
    }
}
