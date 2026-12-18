using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// The stored licence is checked again at more than one independent point (S1.74a-r1, FR-KRN-ENT-07): the file is rebuilt from the control plane's row and its
/// signature verified with the key it names (on premises: only a vendor key built into the release, R-1255), at host start (<see cref="LicenceStartupCheck"/>)
/// and before the worker runs a customer's jobs (<c>JobWorker</c>: a licence that does not verify is no licence, fail closed). A row changed after signing,
/// claims, dates or version, no longer verifies. The key's validity period and a later revocation of the key do not matter here: they are checked when a file is
/// taken (<see cref="EntitlementVerifier"/>), and a licence already in force is not taken away by the key's end. Answers are cached by the exact row, so each row is
/// verified once per process.
/// </summary>
public static class StoredLicenceCheck
{
    private static readonly ConcurrentDictionary<string, string?> Answers = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte[]?> Keys = new(StringComparer.Ordinal);

    /// <summary>Why the customer's licence in force does not verify, or null when it does (or the customer has no licence in force: that is Locked already).</summary>
    public static async Task<string?> ProblemAsync(ControlPlaneOptions options, ResolvedTenant tenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tenant);
        var today = Erp.Kernel.Domain.Entitlements.LicenceStates.Today(now, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(null));
        var record = EntitlementSelection.InForce(tenant.Entitlements, today);
        if (record is null)
        {
            return null;
        }

        var trust = options.LicenceTrust;
        var cacheKey = CacheKey(tenant.CustomerCode, record, TrustLabel(trust));
        if (Answers.TryGetValue(cacheKey, out var known))
        {
            return known;
        }

        var answer = await CheckAsync(options, tenant.CustomerCode, record, trust, cancellationToken).ConfigureAwait(false);
        Answers[cacheKey] = answer;
        return answer;
    }

    /// <summary>
    /// Why one stored row does not verify, or null (review S1.74a2 M1: the maintenance check reads its date only from a verified row). Cached by the exact row.
    /// </summary>
    public static async Task<string?> RecordProblemAsync(ControlPlaneOptions options, string code, EntitlementRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(record);
        var trust = options.LicenceTrust;
        var cacheKey = CacheKey(code, record, TrustLabel(trust));
        if (Answers.TryGetValue(cacheKey, out var known))
        {
            return known;
        }

        var answer = await CheckAsync(options, code, record, trust, cancellationToken).ConfigureAwait(false);
        Answers[cacheKey] = answer;
        return answer;
    }

    private static async Task<string?> CheckAsync(ControlPlaneOptions options, string code, EntitlementRecord record, EntitlementTrust? trust, CancellationToken cancellationToken)
    {
        if (record.Signature is not { Length: > 0 } signature || record.SigningKeyId is not { Length: > 0 } keyId)
        {
            return "the stored licence has no signature";
        }

        byte[]? publicKey;
        if (trust is not null)
        {
            publicKey = trust.PublicKey(keyId);
        }
        else if (!Keys.TryGetValue(keyId, out publicKey))
        {
            await using var cp = new NpgsqlConnection(options.ConnectionString);
            await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
            publicKey = await Sql.ScalarAsync<byte[]>(cp, null, "select public_key from cp.signing_keys where key_id = $1 and purpose = 'entitlement'", cancellationToken, keyId).ConfigureAwait(false);
            Keys[keyId] = publicKey;
        }

        if (publicKey is null)
        {
            return $"signing key '{keyId}' of the stored licence is not trusted here";
        }

        try
        {
            var payload = new EntitlementPayload(code, record.Version, record.Edition, record.EffectiveFrom, record.ExpiresAt, JsonNode.Parse(record.ClaimsJson)!.AsObject(), record.LicenceId);
            return new SignedEntitlement(payload, keyId, Convert.FromBase64String(signature)).Verify(publicKey)
                ? null
                : $"the stored licence version {record.Version} does not match its signature (changed after signing)";
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or CryptographicException or System.Text.Json.JsonException)
        {
            return $"the stored licence version {record.Version} cannot be read: {e.GetType().Name}";
        }
    }

    /// <summary>Which keys answered: the control plane's registered keys, or one trust list by identity (a process may hold more than one list, review S1.74a2).</summary>
    private static string TrustLabel(EntitlementTrust? trust) =>
        trust is null ? "db" : "trust:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(trust).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string CacheKey(string code, EntitlementRecord record, string trust) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f', code, record.Id, record.Version, record.Edition, record.EffectiveFrom, record.ExpiresAt,
            record.ClaimsJson, record.LicenceId, record.Signature, record.SigningKeyId, trust))));
}
