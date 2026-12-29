using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Erp.Kernel.Infrastructure.ControlPlane.Offboarding;

/// <summary>
/// The certificate of a deletion (slice G19, R-3379; FR-KRN-TEN-10): what was destroyed (counts), what is kept and why, who asked, approved and started, and until when copies outside the product still exist.
/// It is signed (ECDSA P-256 with SHA-256 over the canonical JSON) with a platform key of its own, which <c>migrate</c> makes and the product never renews, so it can be checked years later; the file carries
/// the public key, and openssl can check it without the product (docs/runbooks/customer-leaves.md). After a restore from before the deletion it is also the proof that the deletion may be repeated (R-3378).
/// </summary>
internal static class DeletionCertificate
{
    public const string Format = "erp.deletion-certificate/1";

    /// <summary>The number: the day and a piece of the closing's own id, so it never repeats, whatever backup of the registry is restored.</summary>
    public static string Number(DateTimeOffset at, Guid closing) => $"D-{at.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{closing.ToString("N")[^8..].ToUpperInvariant()}";

    public static async Task<ECDsaSecurityKey> KeyAsync(ISecretStore secrets, DateTimeOffset now, CancellationToken ct)
    {
        await TokenSigningKeys.EnsureAsync(secrets, "dc-" + now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), TokenSigningKeys.CertificatePrefix, ct).ConfigureAwait(false);
        var keys = await TokenSigningKeys.LoadAsync(secrets, TokenSigningKeys.CertificatePrefix, ct).ConfigureAwait(false);
        return (ECDsaSecurityKey)keys!.Current;
    }

    public static string Sign(ECDsaSecurityKey key, JsonObject certificate) => Convert.ToBase64String(key.ECDsa.SignData(CanonicalJson.Bytes(certificate), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    /// <summary>How the signature was made, in the file.</summary>
    public const string Algorithm = "ECDSA P-256, SHA-256, DER, over the bytes of signed";

    /// <summary>The very bytes that were signed, so that openssl can check them without the product: the same words as the certificate, in canonical form.</summary>
    public static string SignedText(JsonObject certificate) => Convert.ToBase64String(CanonicalJson.Bytes(certificate));

    public static string PublicKey(ECDsaSecurityKey key) => Convert.ToBase64String(key.ECDsa.ExportSubjectPublicKeyInfo());

    /// <summary>The certificate in a file made by this platform, or null: another key, a changed word, another kind of file. The public key inside the file is never trusted.</summary>
    public static async Task<JsonObject?> ReadAsync(ISecretStore secrets, string? file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file) || file.Length > 100_000)
        {
            return null;
        }

        JsonObject certificate;
        byte[] signature;
        try
        {
            var root = JsonNode.Parse(file) as JsonObject;
            certificate = root?["certificate"] as JsonObject ?? [];
            signature = Convert.FromBase64String((string?)root?["signature"] ?? string.Empty);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }

        var keys = await TokenSigningKeys.LoadAsync(secrets, TokenSigningKeys.CertificatePrefix, ct).ConfigureAwait(false);
        var signed = CanonicalJson.Bytes(certificate);
        return certificate["format"] is JsonValue f && f.ToString() == Format
            && keys?.Validation.OfType<ECDsaSecurityKey>().Any(k => k.ECDsa.VerifyData(signed, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) == true ? certificate : null;
    }
}
