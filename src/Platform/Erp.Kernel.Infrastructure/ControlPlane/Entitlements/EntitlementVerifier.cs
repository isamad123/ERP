using Erp.Kernel.Domain.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.Entitlements;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// The checks every signed entitlement passes before the platform stores it, at provisioning and at <c>entitlement
/// apply</c> (FR-KRN-ENT-01; slice S1.09 rulings Q1 and Q3; spec 02 section 25 entitlement testing). Each refusal names
/// its reason: an unknown signing key, a revoked key, a key outside its validity, a signature that does not match the
/// payload (tampered), claims that break the key catalogue.
/// </summary>
public static class EntitlementVerifier
{
    /// <summary>
    /// Checks the signing key and the signature, then the licence id against the revocation list, then the claims; returns the parsed claims. With
    /// <paramref name="trust"/> (an on-premises installation, R-1255) the key must be one built into the release; a key the database also holds must not be
    /// revoked there. Without it the key is the control plane's registered entitlement key.
    /// </summary>
    public static async Task<EntitlementClaims> VerifyAsync(NpgsqlConnection controlPlane, NpgsqlTransaction? transaction, SignedEntitlement entitlement, DateTimeOffset now, CancellationToken cancellationToken, EntitlementTrust? trust = null)
    {
        ArgumentNullException.ThrowIfNull(entitlement);
        if (trust is not null)
        {
            var embedded = trust.PublicKey(entitlement.KeyId)
                ?? throw new InvalidOperationException($"Signing key '{entitlement.KeyId}' is not one of the vendor keys built into this release; on premises no other key is accepted.");
            var revokedHere = await Sql.ScalarAsync<bool>(controlPlane, transaction,
                "select exists (select 1 from cp.signing_keys where key_id = $1 and purpose = 'entitlement' and revoked_at is not null)", cancellationToken, entitlement.KeyId).ConfigureAwait(false);
            if (revokedHere)
            {
                throw new InvalidOperationException($"Signing key '{entitlement.KeyId}' was revoked; entitlements it signed are refused.");
            }

            if (!entitlement.Verify(embedded))
            {
                throw new InvalidOperationException("The entitlement signature is not valid (the file was changed after signing, or signed with another key).");
            }
        }
        else
        {
            await using var command = Sql.Command(controlPlane, transaction,
                "select public_key, valid_from, valid_to, revoked_at from cp.signing_keys where key_id = $1 and purpose = 'entitlement'", [entitlement.KeyId]);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"Signing key '{entitlement.KeyId}' is not a registered entitlement key.");
            }

            var publicKey = reader.GetFieldValue<byte[]>(0);
            if (!reader.IsDBNull(3))
            {
                throw new InvalidOperationException($"Signing key '{entitlement.KeyId}' was revoked; entitlements it signed are refused.");
            }

            if (reader.GetFieldValue<DateTimeOffset>(1) > now || (!reader.IsDBNull(2) && reader.GetFieldValue<DateTimeOffset>(2) <= now))
            {
                throw new InvalidOperationException($"Signing key '{entitlement.KeyId}' is not valid at this time.");
            }

            if (!entitlement.Verify(publicKey))
            {
                throw new InvalidOperationException("The entitlement signature is not valid (the file was changed after signing, or signed with another key).");
            }
        }

        // R-1259: a revoked licence id is refused wherever a file is taken (apply, provisioning, upload, relay registration).
        if (entitlement.Payload.LicenceId is { } licenceId
            && await Sql.ScalarAsync<bool>(controlPlane, transaction, "select exists (select 1 from cp.licence_revocations where licence_id = $1)", cancellationToken, licenceId).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Licence {licenceId} was revoked by the vendor; ask the vendor for a new licence file.");
        }

        return EntitlementCatalogs.Parse(entitlement.Payload.Claims);
    }
}
