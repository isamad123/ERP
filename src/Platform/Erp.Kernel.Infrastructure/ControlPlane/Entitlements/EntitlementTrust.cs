using System.Text.Json.Nodes;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>
/// The vendor's licence public keys an on-premises installation trusts (S1.74a-r1, FR-KRN-ENT-02, R-1255): built into the release as the embedded resource
/// <c>entitlement-trust.json</c>, so a key registered in the installation's own database but not built in is refused (fail closed). The repository ships an
/// empty list; the release package writes the vendor's keys (<c>package.sh --entitlement-trust</c>). Tests give their own list through <see cref="Of"/>.
/// </summary>
public sealed class EntitlementTrust
{
    private readonly Dictionary<string, (byte[] Key, string Purpose)> _keys;

    private EntitlementTrust(Dictionary<string, (byte[] Key, string Purpose)> keys) => _keys = keys;

    /// <summary>The list built into this release.</summary>
    public static EntitlementTrust Embedded { get; } = Load();

    /// <summary>A list of (key id, SubjectPublicKeyInfo DER, purpose <c>entitlement</c> or <c>revocation</c>).</summary>
    public static EntitlementTrust Of(IEnumerable<(string KeyId, byte[] PublicKey, string Purpose)> keys) =>
        new(keys.ToDictionary(k => k.KeyId, k => (k.PublicKey, k.Purpose), StringComparer.Ordinal));

    public int Count => _keys.Count;

    /// <summary>The public key of <paramref name="keyId"/> for <paramref name="purpose"/>, or null when this build does not trust it for that.</summary>
    public byte[]? PublicKey(string keyId, string purpose = "entitlement") =>
        _keys.TryGetValue(keyId, out var key) && key.Purpose == purpose ? key.Key : null;

    /// <summary>
    /// Reads a trust file: <c>{"keys": [{"key_id": "...", "public_key": "base64 SubjectPublicKeyInfo", "purpose": "entitlement|revocation"}]}</c> (purpose
    /// <c>entitlement</c> when absent; a revocation list key signs the vendor's revocation lists, FR-KRN-ENT-10).
    /// </summary>
    public static EntitlementTrust Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("The entitlement trust file is not a JSON object.");
        var keys = new Dictionary<string, (byte[] Key, string Purpose)>(StringComparer.Ordinal);
        foreach (var entry in root["keys"] as JsonArray ?? throw new InvalidDataException("The entitlement trust file has no keys list."))
        {
            var keyId = entry?["key_id"]?.GetValue<string>() is { Length: > 0 } id ? id : throw new InvalidDataException("A trusted key has no key_id.");
            var publicKey = Convert.FromBase64String(entry["public_key"]?.GetValue<string>() ?? throw new InvalidDataException($"Trusted key {keyId} has no public_key."));
            using var check = System.Security.Cryptography.ECDsa.Create();
            check.ImportSubjectPublicKeyInfo(publicKey, out _); // a broken key fails here, at start, not at the first licence
            var purpose = entry["purpose"]?.GetValue<string>() ?? "entitlement";
            if (purpose is not ("entitlement" or "revocation"))
            {
                throw new InvalidDataException($"Trusted key {keyId} has purpose '{purpose}'; only entitlement and revocation keys are trusted here.");
            }

            if (!keys.TryAdd(keyId, (publicKey, purpose)))
            {
                throw new InvalidDataException($"Trusted key {keyId} is listed twice.");
            }
        }

        return new EntitlementTrust(keys);
    }

    private static EntitlementTrust Load()
    {
        using var stream = typeof(EntitlementTrust).Assembly.GetManifestResourceStream("Erp.Kernel.Infrastructure.ControlPlane.Entitlements.entitlement-trust.json")
            ?? throw new InvalidOperationException("The entitlement trust list is not built into this release.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }
}
