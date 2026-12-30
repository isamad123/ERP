using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NSec.Cryptography;

namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// Argon2id password hashes (slice S1.05 build item 1) through libsodium (NSec). Parameters follow the OWASP minimum
/// (19 MiB, 2 passes, 1 lane) and are written into the PHC string, so stronger settings can be introduced later and
/// old hashes upgraded at the next successful sign-in (<see cref="Verify"/> reports <c>needsRehash</c>).
/// </summary>
/// Each hash takes 19 MiB, so at most a few run at once per process (S1.05 review finding 5): beyond that a call waits
/// up to <c>maxWait</c> and then fails with <see cref="PasswordHasherBusyException"/> instead of exhausting memory.
public sealed class Argon2idPasswordHasher : IPasswordHasher, IDisposable
{
    public const string AlgorithmLabel = "argon2id-v1";
    private const int MemoryKib = 19 * 1024;
    private const int Passes = 2;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    private readonly SemaphoreSlim _gate;
    private readonly TimeSpan _maxWait;

    public Argon2idPasswordHasher()
        : this(Math.Max(2, Environment.ProcessorCount), TimeSpan.FromSeconds(10))
    {
    }

    public Argon2idPasswordHasher(int maxConcurrent, TimeSpan maxWait)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        _gate = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _maxWait = maxWait;
    }

    public string Algorithm => AlgorithmLabel;

    public void Dispose() => _gate.Dispose();

    public string Hash(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Derive(password, salt, MemoryKib, Passes);
        return string.Create(CultureInfo.InvariantCulture, $"$argon2id$v=19$m={MemoryKib},t={Passes},p=1${B64(salt)}${B64(hash)}");
    }

    public bool Verify(string password, string storedHash, string algorithm, out bool needsRehash)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(storedHash);
        needsRehash = false;
        if (algorithm != AlgorithmLabel || !TryParse(storedHash, out var memory, out var passes, out var salt, out var expected))
        {
            return false;
        }

        var actual = Derive(password, salt, memory, passes);
        var ok = CryptographicOperations.FixedTimeEquals(actual, expected);
        needsRehash = ok && (memory != MemoryKib || passes != Passes);
        return ok;
    }

    private byte[] Derive(string password, byte[] salt, int memoryKib, int passes)
    {
        if (!_gate.Wait(_maxWait))
        {
            throw new PasswordHasherBusyException();
        }

        try
        {
            var parameters = new Argon2Parameters { DegreeOfParallelism = 1, MemorySize = memoryKib, NumberOfPasses = passes };
            var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(in parameters);
            return algorithm.DeriveBytes(password, salt, HashBytes);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool TryParse(string phc, out int memory, out int passes, out byte[] salt, out byte[] hash)
    {
        memory = passes = 0;
        salt = hash = [];
        var parts = phc.Split('$');
        if (parts.Length != 6 || parts[1] != "argon2id" || parts[2] != "v=19")
        {
            return false;
        }

        foreach (var item in parts[3].Split(','))
        {
            var kv = item.Split('=');
            if (kv.Length != 2 || !int.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return false;
            }

            switch (kv[0])
            {
                case "m": memory = value; break;
                case "t": passes = value; break;
                case "p" when value == 1: break;
                default: return false;
            }
        }

        try
        {
            salt = Convert.FromBase64String(Pad(parts[4]));
            hash = Convert.FromBase64String(Pad(parts[5]));
        }
        catch (FormatException)
        {
            return false;
        }

        return memory >= 8 * 1024 && passes >= 1 && salt.Length >= 16 && hash.Length == HashBytes;
    }

    private static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=');

    private static string Pad(string s) => s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '=');
}

/// <summary>
/// High-entropy random tokens (activation, sign-in challenges, refresh tokens). Only their SHA-256 is stored (CR-010):
/// with 256 random bits a fast hash is enough, unlike passwords.
/// </summary>
public static class OpaqueTokens
{
    public static string New() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    /// <summary>A recovery code a person can type: 10 base32 characters in two groups (50 random bits).</summary>
    public static string NewRecoveryCode()
    {
        var text = Domain.Identity.Base32.Encode(RandomNumberGenerator.GetBytes(7))[..10];
        return text[..5] + "-" + text[5..];
    }

    public static string NormalizeRecoveryCode(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        var clean = code.Replace("-", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return clean.Length == 10 ? clean[..5] + "-" + clean[5..] : clean;
    }
}

/// <summary>
/// AES-256-GCM field encryption for <c>enc</c> columns (spec 03 section 3.3; slice S1.05 ruling P7). The purpose (for
/// example <c>iam.mfa_devices.secret</c>) is bound as associated data, so a ciphertext cannot be moved to another column.
/// Format: version byte (1) | key version byte | 12-byte nonce | 16-byte tag | ciphertext. Envelope keys (S1.07)
/// will use a new version byte; version 1 stays readable.
/// </summary>
public sealed class AesGcmFieldEncryptor : IFieldEncryptor
{
    private const byte FormatVersion = 1;
    private readonly byte[] _key;
    private readonly byte _keyVersion;

    public AesGcmFieldEncryptor(byte[] key, byte keyVersion)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException("A field key is 32 bytes.", nameof(key));
        }

        _key = key.ToArray();
        _keyVersion = keyVersion;
    }

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, string purpose)
    {
        var output = new byte[2 + 12 + 16 + plaintext.Length];
        output[0] = FormatVersion;
        output[1] = _keyVersion;
        var nonce = output.AsSpan(2, 12);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plaintext, output.AsSpan(30), output.AsSpan(14, 16), Encoding.UTF8.GetBytes(purpose));
        return output;
    }

    public byte[] Decrypt(ReadOnlySpan<byte> ciphertext, string purpose)
    {
        if (ciphertext.Length < 30 || ciphertext[0] != FormatVersion || ciphertext[1] != _keyVersion)
        {
            throw new CryptographicException("Unknown field ciphertext format or key version.");
        }

        var plaintext = new byte[ciphertext.Length - 30];
        using var aes = new AesGcm(_key, 16);
        aes.Decrypt(ciphertext.Slice(2, 12), ciphertext[30..], ciphertext.Slice(14, 16), plaintext, Encoding.UTF8.GetBytes(purpose));
        return plaintext;
    }

    public byte[] BlindIndex(ReadOnlySpan<byte> normalizedPlaintext, string purpose)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, info: Encoding.UTF8.GetBytes("blind-index:" + purpose));
        return HMACSHA256.HashData(key, normalizedPlaintext);
    }
}

/// <summary>
/// The customer's field keys in the secret store (<c>tenants/{code}/field-key-v{n}</c>). Version 1 is created when the customer's database is migrated
/// (provisioning and the fleet migrator, one process), never lazily by the API, so two API instances can never create different keys for the same customer.
/// S1.74a2 (FR-ADM-SEC-04, R-1380): a rotation adds version n+1. The index <c>tenants/{code}/field-key-index</c> names the version new values are encrypted
/// with and every version still readable; without an index there is only version 1. Old versions are never removed by the product: a value encrypted with one
/// may remain (a locked record, a sealed copy inside a document) and must stay readable. Blind indexes always use version 1, so a rotation never changes a lookup.
/// </summary>
public static class TenantFieldKeys
{
    /// <summary>The first version, made at provisioning; also the key of every blind index.</summary>
    public const byte KeyVersion = 1;

    public static string Reference(string tenantCode) => Reference(tenantCode, KeyVersion);

    public static string Reference(string tenantCode, int version) => $"tenants/{tenantCode}/field-key-v{version}";

    public static string IndexReference(string tenantCode) => $"tenants/{tenantCode}/field-key-index";

    public static async Task EnsureAsync(ISecretStore secrets, string tenantCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (await secrets.GetAsync(Reference(tenantCode), cancellationToken).ConfigureAwait(false) is null)
        {
            await secrets.PutAsync(Reference(tenantCode), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The index: the version new values use and the readable versions (version 1 alone when none was written).</summary>
    public static async Task<FieldKeyIndex> IndexAsync(ISecretStore secrets, string tenantCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var text = await secrets.GetAsync(IndexReference(tenantCode), cancellationToken).ConfigureAwait(false);
        return text is null ? FieldKeyIndex.First : JsonSerializer.Deserialize<FieldKeyIndex>(text) ?? FieldKeyIndex.First;
    }

    public static Task PutIndexAsync(ISecretStore secrets, string tenantCode, FieldKeyIndex index, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        return secrets.PutAsync(IndexReference(tenantCode), JsonSerializer.Serialize(index), cancellationToken);
    }

    /// <summary>Every readable version of the customer's field key, new values with the current one; throws when a version named by the index is missing.</summary>
    public static async Task<VersionedFieldEncryptor> LoadAsync(ISecretStore secrets, string tenantCode, CancellationToken cancellationToken, Func<byte, IFieldEncryptor?>? newer = null)
    {
        var index = await IndexAsync(secrets, tenantCode, cancellationToken).ConfigureAwait(false);
        var keys = new Dictionary<byte, byte[]>();
        foreach (var version in index.Readable.Append(index.Current).Append(KeyVersion).Distinct())
        {
            var stored = await secrets.GetAsync(Reference(tenantCode, version), cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"No field key version {version} for customer {tenantCode}; run the migrator (it creates the first key).");
            keys[(byte)version] = Convert.FromBase64String(stored);
        }

        return new VersionedFieldEncryptor(keys, (byte)index.Current, newer);
    }
}

/// <summary>The field key index (S1.74a2, R-1380): the version new values use and every version that is read.</summary>
public sealed record FieldKeyIndex(int Current, IReadOnlyList<int> Readable)
{
    public static FieldKeyIndex First { get; } = new(TenantFieldKeys.KeyVersion, [TenantFieldKeys.KeyVersion]);
}

/// <summary>
/// The customer's field encryptor over every readable key version (S1.74a2, R-1380): encrypts with the current version, decrypts by the version byte of the
/// ciphertext, and makes blind indexes with version 1 only (a rotation never changes a lookup).
/// </summary>
public sealed class VersionedFieldEncryptor : IFieldEncryptor
{
    private readonly Dictionary<byte, AesGcmFieldEncryptor> _byVersion;
    private readonly AesGcmFieldEncryptor _current;

    private readonly Func<byte, IFieldEncryptor?>? _newer;

    /// <param name="keys">Every readable version.</param>
    /// <param name="current">The version new values use.</param>
    /// <param name="newer">Review S1.74a2 M4: where a value of a version this set does not hold is opened instead (the process's freshest keys of the customer), so an
    /// operation that kept this set across a rotation still reads values written after it.</param>
    public VersionedFieldEncryptor(IReadOnlyDictionary<byte, byte[]> keys, byte current, Func<byte, IFieldEncryptor?>? newer = null)
    {
        _newer = newer;
        ArgumentNullException.ThrowIfNull(keys);
        _byVersion = keys.ToDictionary(k => k.Key, k => new AesGcmFieldEncryptor(k.Value, k.Key));
        _current = _byVersion.TryGetValue(current, out var c) ? c : throw new ArgumentException("The current key version has no key.", nameof(current));
        if (!_byVersion.ContainsKey(TenantFieldKeys.KeyVersion))
        {
            throw new ArgumentException("Version 1 (the blind-index key) is required.", nameof(keys));
        }

        Current = current;
    }

    public byte Current { get; }

    public IReadOnlyCollection<byte> Versions => _byVersion.Keys;

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, string purpose) => _current.Encrypt(plaintext, purpose);

    public byte[] Decrypt(ReadOnlySpan<byte> ciphertext, string purpose)
    {
        if (ciphertext.Length >= 2 && _byVersion.TryGetValue(ciphertext[1], out var key))
        {
            return key.Decrypt(ciphertext, purpose);
        }

        return ciphertext.Length >= 2 && _newer?.Invoke(ciphertext[1]) is { } newer && !ReferenceEquals(newer, this)
            ? newer.Decrypt(ciphertext, purpose)
            : throw new CryptographicException("Unknown field ciphertext format or key version.");
    }

    public byte[] BlindIndex(ReadOnlySpan<byte> normalizedPlaintext, string purpose) => _byVersion[TenantFieldKeys.KeyVersion].BlindIndex(normalizedPlaintext, purpose);

    /// <summary>The key version of a field ciphertext, or null when the bytes are not one.</summary>
    public static byte? VersionOf(ReadOnlySpan<byte> ciphertext) => ciphertext.Length >= 30 && ciphertext[0] == 1 ? ciphertext[1] : null;
}

/// <summary>
/// The bound customer's field encryptor, its keys cached per customer and read again at most every <see cref="FieldKeyCache.RefreshAfter"/>. Review S1.74a2 M4
/// (R-1389): every read of the index is acknowledged in the customer's <c>iam.field_key_hosts</c> (this process, the version it encrypts with, the highest it reads),
/// and the rotation job switches only when every process seen recently can read the new version.
/// </summary>
public sealed class TenantFieldEncryptorProvider(ITenantContext tenant, ISecretStore secrets, FieldKeyCache cache, ITenantConnectionProvider? connections = null) : IFieldEncryptorProvider
{
    public async ValueTask<IFieldEncryptor> GetAsync(CancellationToken cancellationToken)
    {
        var code = tenant.TenantCode;
        var now = Environment.TickCount64;

        // G31: a test copy that is made again has new keys under the same name, so for a copy the kept keys count only while the store still holds the same first key.
        var first = tenant.EnvironmentType == Application.ControlPlane.Tenancy.EnvironmentTypes.Production ? null
            : await secrets.GetAsync(TenantFieldKeys.Reference(code), cancellationToken).ConfigureAwait(false);
        if (cache.Keys.TryGetValue(code, out var cached) && now - cached.LoadedAt < (long)cache.RefreshAfter.TotalMilliseconds && cached.FirstKey == first)
        {
            return cached.Encryptor;
        }

        var encryptor = await TenantFieldKeys.LoadAsync(secrets, code, cancellationToken,
            version => cache.Keys.TryGetValue(code, out var fresh) && fresh.Encryptor is VersionedFieldEncryptor v && v.Versions.Contains(version) ? v : null).ConfigureAwait(false);
        cache.Keys[code] = (encryptor, now, first);
        if (connections is not null)
        {
            await FieldKeyHosts.AcknowledgeAsync(connections.DataSource, encryptor, cancellationToken).ConfigureAwait(false);
        }

        return encryptor;
    }
}

/// <summary>The acknowledgements of the field-key versions each process holds (review S1.74a2 M4, R-1389; table <c>iam.field_key_hosts</c>).</summary>
public static class FieldKeyHosts
{
    /// <summary>This process: machine, process id and a start marker (a process id may be reused after a restart).</summary>
    public static string HostId { get; } = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>Records that this process holds <paramref name="encryptor"/>'s versions. A failure is not the caller's: the rotation then waits for this process.</summary>
    public static async Task AcknowledgeAsync(System.Data.Common.DbDataSource dataSource, VersionedFieldEncryptor encryptor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(encryptor);
        try
        {
            await using var c = await IdentityDb.OpenAsync(dataSource, cancellationToken).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, null, """
                insert into iam.field_key_hosts (id, host_id, key_version, readable_max, seen_at, created_at, created_by, updated_at, updated_by)
                values (gen_random_uuid(), $1, $2, $3, now(), now(), $4, now(), $4)
                on conflict (host_id) do update set key_version = excluded.key_version, readable_max = excluded.readable_max, seen_at = excluded.seen_at, updated_at = excluded.updated_at,
                    row_version = iam.field_key_hosts.row_version + 1
                """, cancellationToken, HostId, (int)encryptor.Current, (int)encryptor.Versions.Max(), ControlPlane.Provisioning.BaselineSeed.SystemUserId).ConfigureAwait(false);
        }
        catch (Npgsql.NpgsqlException)
        {
            // Not recorded: a rotation keeps waiting for this process until a later read records it.
        }
    }

    /// <summary>
    /// The processes seen within <paramref name="window"/> that cannot read <paramref name="version"/> yet, or with <paramref name="encrypting"/> that do not encrypt
    /// with it yet (empty = every process is there).
    /// </summary>
    public static async Task<IReadOnlyList<string>> BehindAsync(System.Data.Common.DbDataSource dataSource, int version, bool encrypting, TimeSpan window, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(dataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, encrypting
            ? "select host_id from iam.field_key_hosts where seen_at > now() - $1 and key_version < $2 order by host_id"
            : "select host_id from iam.field_key_hosts where seen_at > now() - $1 and readable_max < $2 order by host_id", window, version);
        var hosts = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            hosts.Add(reader.GetString(0));
        }

        return hosts;
    }
}

/// <summary>Process-wide cache of customer field encryptors (singleton).</summary>
public sealed class FieldKeyCache
{
    /// <summary>How long a host keeps a customer's keys before reading the index again (a rotation waits twice this before using a new version).</summary>
    public static readonly TimeSpan DefaultRefresh = TimeSpan.FromSeconds(60);

    public TimeSpan RefreshAfter { get; init; } = DefaultRefresh;

    internal ConcurrentDictionary<string, (IFieldEncryptor Encryptor, long LoadedAt, string? FirstKey)> Keys { get; } = new(StringComparer.Ordinal);

    /// <summary>Forgets a customer's keys (this process reads them again at the next use).</summary>
    public void Forget(string tenantCode) => Keys.TryRemove(tenantCode, out _);
}

/// <summary>
/// ES256 keys that sign access tokens (slice S1.05 build item 5). The secret store holds the index
/// (<c>platform/token-signing/index</c>: current key id and all key ids still accepted) and each private key in PEM
/// (<c>platform/token-signing/{kid}</c>). Rotation adds a key and makes it current; the previous key keeps validating
/// tokens until it is dropped from the index.
/// </summary>
public sealed class TokenSigningKeys
{
    public const string IndexReference = "platform/token-signing/index";

    /// <summary>Secret-store folder of the customer token keys (S1.05).</summary>
    public const string CustomerPrefix = "platform/token-signing/";

    /// <summary>Secret-store folder of the platform console's own token keys (slice S1.17a, ruling Q1): never used for customer tokens.</summary>
    public const string ConsolePrefix = "platform/console-token-signing/";

    /// <summary>
    /// Secret-store folder of the key that signs the certificates of deleted customers (slice G19, R-3379): made by <c>migrate</c>, never renewed by the product, so a certificate can still be checked years later.
    /// </summary>
    public const string CertificatePrefix = "platform/deletion-certificate-signing/";

    private TokenSigningKeys(SecurityKey current, IReadOnlyList<SecurityKey> validation)
    {
        Current = current;
        Validation = validation;
    }

    public SecurityKey Current { get; }

    /// <summary>Public keys of every key id in the index (current first).</summary>
    public IReadOnlyList<SecurityKey> Validation { get; }

    public static string KeyReference(string keyId) => CustomerPrefix + keyId;

    /// <summary>Creates the first key when none exists (run by the migrator's <c>migrate</c> command).</summary>
    public static Task EnsureAsync(ISecretStore secrets, string newKeyId, CancellationToken cancellationToken) =>
        EnsureAsync(secrets, newKeyId, CustomerPrefix, cancellationToken);

    /// <summary>Creates the first key of the folder <paramref name="prefix"/> when none exists.</summary>
    public static async Task EnsureAsync(ISecretStore secrets, string newKeyId, string prefix, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        if (await secrets.GetAsync(prefix + "index", cancellationToken).ConfigureAwait(false) is null)
        {
            await RotateAsync(secrets, newKeyId, prefix, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds a new key and makes it current; older keys stay accepted (at most the last three are kept).</summary>
    public static Task RotateAsync(ISecretStore secrets, string newKeyId, CancellationToken cancellationToken) =>
        RotateAsync(secrets, newKeyId, CustomerPrefix, cancellationToken);

    public static async Task RotateAsync(ISecretStore secrets, string newKeyId, string prefix, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await secrets.PutAsync(prefix + newKeyId, key.ExportPkcs8PrivateKeyPem(), cancellationToken).ConfigureAwait(false);
        var index = await ReadIndexAsync(secrets, prefix, cancellationToken).ConfigureAwait(false);
        var ids = new[] { newKeyId }.Concat(index?.Keys ?? []).Distinct(StringComparer.Ordinal).Take(3).ToList();
        await secrets.PutAsync(prefix + "index", JsonSerializer.Serialize(new KeyIndex(newKeyId, ids)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads the keys; null when no key has been created yet.</summary>
    public static Task<TokenSigningKeys?> LoadAsync(ISecretStore secrets, CancellationToken cancellationToken) =>
        LoadAsync(secrets, CustomerPrefix, cancellationToken);

    public static async Task<TokenSigningKeys?> LoadAsync(ISecretStore secrets, string prefix, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        var index = await ReadIndexAsync(secrets, prefix, cancellationToken).ConfigureAwait(false);
        if (index is null)
        {
            return null;
        }

        var keys = new List<SecurityKey>();
        foreach (var id in index.Keys)
        {
            var pem = await secrets.GetAsync(prefix + id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Token signing key {id} is listed but missing from the secret store.");
            var ec = ECDsa.Create();
            ec.ImportFromPem(pem);
            keys.Add(new ECDsaSecurityKey(ec) { KeyId = id });
        }

        return new TokenSigningKeys(keys.First(k => k.KeyId == index.Current), keys);
    }

    /// <summary>The key ids of the folder, current first, without any key material (the keys page, FR-ADM-SEC-04); empty when none exists.</summary>
    public static async Task<IReadOnlyList<string>> KeyIdsAsync(ISecretStore secrets, string prefix, CancellationToken cancellationToken)
    {
        var index = await ReadIndexAsync(secrets, prefix, cancellationToken).ConfigureAwait(false);
        return index is null ? [] : [index.Current, .. index.Keys.Where(k => k != index.Current)];
    }

    private static async Task<KeyIndex?> ReadIndexAsync(ISecretStore secrets, string prefix, CancellationToken cancellationToken)
    {
        var text = await secrets.GetAsync(prefix + "index", cancellationToken).ConfigureAwait(false);
        return text is null ? null : JsonSerializer.Deserialize<KeyIndex>(text);
    }

    private sealed record KeyIndex(string Current, List<string> Keys);
}

/// <summary>
/// Short-lived ES256 access tokens (5 minutes, ruling Q3) with the S1.03 contract: <c>sub</c> (user id), <c>tenant</c>
/// (customer code), plus <c>sid</c> (session id) and the key id in the header.
/// </summary>
public sealed class JwtAccessTokenIssuer(TokenSigningKeys keys, string issuer, string audience) : IAccessTokenIssuer
{
    /// <summary>
    /// A support token (slice S1.63b, R-762): <c>sub</c> and <c>sg</c> are the grant's id (no user of the customer has it, so the token opens nothing without
    /// the support gate), <c>tenant</c> the customer database's runtime code; it ends with the grant or after 30 minutes, whichever is first, and is never refreshed.
    /// </summary>
    public (string Token, DateTimeOffset ExpiresAt) IssueSupport(Guid grantId, string tenantCode, DateTimeOffset now, DateTimeOffset grantEnds)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var expires = grantEnds < now.AddMinutes(30) ? grantEnds : now.AddMinutes(30);
        var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([new Claim("sub", grantId.ToString()), new Claim("tenant", tenantCode), new Claim(Erp.Kernel.Contracts.Access.SupportGrantCodes.GrantClaim, grantId.ToString())]),
            IssuedAt = now.UtcDateTime,
            // No "not before": the console's clock issues it and the customer's host checks its life; the grant itself is checked on every request (R-762).
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.EcdsaSha256),
        });
        return (token, expires);
    }

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// An OAuth client-credentials access token (FR-KRN-IAM-05; slice S1.74a, R-1261): <c>sub</c> and <see cref="Erp.Kernel.Contracts.Access.ApiClientCodes.TokenClaim"/> are the
    /// client row's id (never a user), the actor claim marks a client, and the scopes it was issued for travel with it; every call is checked again against the client.
    /// </summary>
    public (string Token, DateTimeOffset ExpiresAt) IssueClient(Guid clientRowId, string clientId, string name, string tenantCode, IReadOnlyList<string> scopes, DateTimeOffset now, TimeSpan lifetime, string secretGeneration)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(scopes);
        var expires = now + lifetime;
        List<Claim> claims =
        [
            new Claim("sub", clientRowId.ToString()),
            new Claim("tenant", tenantCode),
            new Claim(Erp.Kernel.Contracts.Access.ApiClientCodes.ActorClaim, Erp.Kernel.Contracts.Access.ApiClientCodes.ActorClaimValue),
            new Claim(Erp.Kernel.Contracts.Access.ApiClientCodes.TokenClaim, clientRowId.ToString()),
            new Claim(Erp.Kernel.Contracts.Access.ApiClientCodes.SecretClaim, secretGeneration),
            new Claim("client_id", clientId),
            new Claim("name", name),
        ];
        claims.AddRange(scopes.Select(s => new Claim(Erp.Kernel.Contracts.Access.ApiClientCodes.ScopeClaim, s)));
        var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.EcdsaSha256),
        });
        return (token, expires);
    }

    public (string Token, DateTimeOffset ExpiresAt) Issue(Guid userId, string tenantCode, Guid sessionId, DateTimeOffset now, Guid? deviceId = null, DateTimeOffset? notAfter = null)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var expires = notAfter is { } end && end < now + Lifetime ? end : now + Lifetime;
        List<Claim> claims = [new Claim("sub", userId.ToString()), new Claim("tenant", tenantCode), new Claim("sid", sessionId.ToString())];
        if (deviceId is { } device)
        {
            claims.Add(new Claim(Erp.Kernel.Contracts.Identity.MobileCodes.DeviceClaim, device.ToString())); // slice S1.61a: device-bound session
        }

        var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Current, SecurityAlgorithms.EcdsaSha256),
        });
        return (token, expires);
    }
}
