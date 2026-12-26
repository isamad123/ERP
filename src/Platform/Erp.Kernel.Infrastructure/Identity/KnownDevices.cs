using System.Security.Cryptography;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Domain.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// <see cref="IKnownDevices"/> without a table of its own: a phone is known by its row in <c>iam.devices</c> (a revoked or blocked one is not), a browser by a mark sealed with the customer's
/// data key (<c>iam.known_browser</c>), which holds nothing but the ids of the last people who signed in there.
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
        var people = await OpenAsync(browserMark, cancellationToken).ConfigureAwait(false);
        var hash = DeviceRules.ValidInstallId(installId) ? OpaqueTokens.Hash(installId!) : null;
        if (people.Length == 0 && hash is null)
        {
            return null;
        }

        // A locked account counts as well: its lockout answers as always, and one that has run out ends only at the next sign-in.
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<Guid?>(c, null, """
            select u.id from iam.users u
            left join iam.devices d on d.user_id = u.id and d.install_id_hash = $2 and d.trust_state not in ('revoked', 'blocked')
            where u.status in ('active', 'locked') and not u.is_deleted and not u.is_system and (u.id = any($1) or d.id is not null)
              and ($3::text is null or lower(u.username) = lower($3) or lower(u.email) = lower($3))
            order by (d.id is not null) desc, array_position($1, u.id)
            limit 1
            """, cancellationToken, people, hash ?? string.Empty, (object?)login?.Trim() ?? DBNull.Value).ConfigureAwait(false);
    }

    public async Task<string?> MarkAsync(string? earlierMark, Guid sessionId, CancellationToken cancellationToken)
    {
        Guid? person;
        await using (var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false))
        {
            person = await IdentityDb.ScalarAsync<Guid?>(c, null, "select user_id from iam.sessions where id = $1", cancellationToken, sessionId).ConfigureAwait(false);
        }

        if (person is not { } id)
        {
            return null;
        }

        var people = (await OpenAsync(earlierMark, cancellationToken).ConfigureAwait(false)).Where(p => p != id).Prepend(id).Take(PeoplePerBrowser);
        return Base64UrlEncoder.Encode((await keys.GetAsync(cancellationToken).ConfigureAwait(false)).Encrypt(people.SelectMany(p => p.ToByteArray()).ToArray(), Purpose));
    }

    /// <summary>The people a mark names; none for a missing, altered or foreign one.</summary>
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
