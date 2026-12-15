using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Erp.BuildingBlocks.Application.Tenancy;

namespace Erp.Kernel.Infrastructure.Notifications.Push.Relay;

/// <summary>The installation's signing key as the secret store keeps it: a P-256 key (PKCS#8, base64), its id and whether the relay accepted it.</summary>
public sealed record InstallationKey(string KeyId, string PrivateKey, string State)
{
    /// <summary>The key waits for the relay to accept it (a registration window is needed, or the call has not been made).</summary>
    public const string Pending = "pending";

    /// <summary>The relay accepted the key.</summary>
    public const string Active = "active";

    public bool IsActive => State == Active;

    /// <summary>Never prints the private key (review S1.77b L2).</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(CultureInfo.InvariantCulture, $"KeyId = {KeyId}, PrivateKey = ***, State = {State}");
        return true;
    }

    /// <summary>The fingerprint, or null when the stored key does not open (a damaged entry must not stop the health page, review S1.77b L3).</summary>
    public string? TryFingerprint()
    {
        try
        {
            return Fingerprint();
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The public key (SubjectPublicKeyInfo, DER).</summary>
    public byte[] PublicKey()
    {
        using var key = Open();
        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>The first 16 hex characters of the SHA-256 of the public key: what the console shows, to be read out over a known channel (review S1.77 H1).</summary>
    public string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(PublicKey()))[..16];

    /// <summary>The key to sign with; the caller disposes it.</summary>
    public ECDsa Open()
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(PrivateKey), out _);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>A new P-256 key, waiting for the relay to accept it.</summary>
    public static InstallationKey Generate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new InstallationKey("inst-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), Convert.ToBase64String(key.ExportPkcs8PrivateKey()), Pending);
    }
}

/// <summary>What the installation last learned about the relay (kept in the secret store beside the key, not a secret: the system health screen and the status command read it).</summary>
public sealed record PushRelayStatus(string Health, DateTimeOffset Since, DateTimeOffset CheckedAt, string? KeyId, int? LicenceVersion, string? Error);

/// <summary>
/// The installation's key and relay state in the secret store (slice S1.77b item 7; R-1090). The key is read and written only here; a text that does not parse is
/// "no key" (never an exception that could quote it). The state is kept in the secret store because both hosts (the worker that sends and the API host that shows
/// the health screen) share it and the customer's database must not change for it (D-35).
/// </summary>
public sealed class InstallationKeyStore(PushRelayClientOptions options, ISecretStore secrets)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public Task<InstallationKey?> GetAsync(CancellationToken ct) => ReadAsync<InstallationKey>(options.KeyRef, ct);

    public Task<InstallationKey?> GetNextAsync(CancellationToken ct) => ReadAsync<InstallationKey>(options.NextRef, ct);

    public Task PutAsync(InstallationKey key, CancellationToken ct) => secrets.PutAsync(options.KeyRef, JsonSerializer.Serialize(key, Json), ct);

    public Task PutNextAsync(InstallationKey key, CancellationToken ct) => secrets.PutAsync(options.NextRef, JsonSerializer.Serialize(key, Json), ct);

    /// <summary>A rotated-in key is the key; the "next" entry is emptied (an empty entry reads as none).</summary>
    public async Task PromoteNextAsync(InstallationKey next, CancellationToken ct)
    {
        await PutAsync(next with { State = InstallationKey.Active }, ct).ConfigureAwait(false);
        await secrets.PutAsync(options.NextRef, string.Empty, ct).ConfigureAwait(false);
    }

    public Task<PushRelayStatus?> StatusAsync(CancellationToken ct) => ReadAsync<PushRelayStatus>(options.StatusRef, ct);

    /// <summary>Records the state; the time it holds since is kept while the word does not change, so "since" means since this state began.</summary>
    public async Task<PushRelayStatus> SetStatusAsync(string health, DateTimeOffset now, string? keyId, int? licenceVersion, string? error, CancellationToken ct)
    {
        var current = await StatusAsync(ct).ConfigureAwait(false);
        var since = current is not null && current.Health == health ? current.Since : now;
        var status = new PushRelayStatus(health, since, now, keyId ?? current?.KeyId, licenceVersion ?? current?.LicenceVersion, error is { Length: > 200 } e ? e[..200] : error);
        await secrets.PutAsync(options.StatusRef, JsonSerializer.Serialize(status, Json), ct).ConfigureAwait(false);
        return status;
    }

    private async Task<T?> ReadAsync<T>(string reference, CancellationToken ct)
        where T : class
    {
        var text = await secrets.GetAsync(reference, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The time as a sortable text, for status lines.</summary>
    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
