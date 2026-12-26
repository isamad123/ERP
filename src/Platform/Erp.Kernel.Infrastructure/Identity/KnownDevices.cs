using System.Security.Cryptography;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Domain.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// <see cref="IKnownDevices"/> without a table of its own: a phone is known by its row in <c>iam.devices</c> (a revoked or blocked one is not), a browser by a mark sealed with the customer's
/// data key (<c>iam.known_browser</c>), which holds nothing but the numbers of the sessions the last people opened there. Such a number says nothing about a person outside this customer's database, and here it leads
/// to one person. The mark ends with a changed or reset password, with "sign out everywhere", with a disabled user, and when that session was ended as not wanted.
/// </summary>
public sealed class KnownDevices(ITenantConnectionProvider database, IFieldEncryptorProvider keys) : IKnownDevices
{
    /// <summary>How many people one browser's mark remembers (a shared computer); it keeps the cookie small.</summary>
    public const int PeoplePerBrowser = 10;

    private const string Purpose = "iam.known_browser";
    private const int IdBytes = 16;

    /// <summary>Longer than a mark of <see cref="PeoplePerBrowser"/> people can be: anything above is not one of ours and is not looked at.</summary>
    private const int MaxMarkLength = 1024;

    public async Task<Guid?> OwnerAsync(string? browserMark, string? installId, string? login, CancellationToken cancellationToken)
    {
        var sessions = await OpenAsync(browserMark, cancellationToken).ConfigureAwait(false);
        var hash = DeviceRules.ValidInstallId(installId) ? OpaqueTokens.Hash(installId!) : null;
        if (sessions.Length == 0 && hash is null)
        {
            return null;
        }

        // A locked account counts as well: its lockout answers as always, and one that has run out ends only at the next sign-in.
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<Guid?>(c, null, $"""
            select u.id
            from (
                select d.user_id, 0 as place from iam.devices d where d.install_id_hash = $2 and d.trust_state not in ('revoked', 'blocked')
                union all
                select s.user_id, array_position($1, s.id) from iam.sessions s
                join iam.user_credentials k on k.user_id = s.user_id
                where s.id = any($1) and s.device_id is null
                  and s.issued_at >= k.password_changed_at and (s.revoked_reason is null or s.revoked_reason in ({IdentityDb.OrdinaryEnds}))
                  and not exists (select 1 from iam.sessions e where e.user_id = s.user_id and e.revoked_at >= s.issued_at
                                  and (e.revoked_reason in ('admin', 'platform_admin_revoked') or e.revoked_reason like 'status\_%'))
            ) known
            join iam.users u on u.id = known.user_id
            where u.status in ('active', 'locked') and not u.is_deleted and not u.is_system
              and ($3::text is null or lower(u.username) = lower($3) or lower(u.email) = lower($3))
            order by known.place
            limit 1
            """, cancellationToken, sessions, hash ?? string.Empty, (object?)login?.Trim() ?? DBNull.Value).ConfigureAwait(false);
    }

    public async Task<string?> MarkAsync(string? earlierMark, Guid sessionId, CancellationToken cancellationToken)
    {
        // Two people of one browser stay side by side; an earlier session of the same person makes room for the new one.
        var earlier = await OpenAsync(earlierMark, cancellationToken).ConfigureAwait(false);
        Guid[] others;
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            others = await IdentityDb.ScalarAsync<Guid[]?>(c, null, """
                select coalesce(array_agg(s.id order by array_position($2, s.id)) filter (where s.id is not null), '{}')
                from iam.sessions mine left join iam.sessions s on s.id = any($2) and s.user_id <> mine.user_id
                where mine.id = $1
                """, cancellationToken, sessionId, earlier).ConfigureAwait(false) ?? [];
        }

        var sessions = others.Prepend(sessionId).Take(PeoplePerBrowser);
        return Base64UrlEncoder.Encode((await keys.GetAsync(cancellationToken).ConfigureAwait(false)).Encrypt(sessions.SelectMany(p => p.ToByteArray()).ToArray(), Purpose));
    }

    /// <summary>The sessions a mark names; none for a missing, altered or foreign one.</summary>
    private async Task<Guid[]> OpenAsync(string? mark, CancellationToken ct)
    {
        if (mark is not { Length: > 0 and <= MaxMarkLength })
        {
            return [];
        }

        try
        {
            var plain = (await keys.GetAsync(ct).ConfigureAwait(false)).Decrypt(Base64UrlEncoder.DecodeBytes(mark), Purpose);
            return plain.Length % IdBytes == 0 ? [.. plain.Chunk(IdBytes).Select(b => new Guid(b))] : [];
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            return [];
        }
    }
}
