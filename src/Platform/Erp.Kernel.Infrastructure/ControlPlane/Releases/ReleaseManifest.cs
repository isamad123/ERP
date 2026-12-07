using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

namespace Erp.Kernel.Infrastructure.ControlPlane.Releases;

/// <summary>One file of a release: its path inside the release folder (forward slashes), SHA-256 (lower-case hex) and size.</summary>
public sealed record ReleaseFile(string Path, string Sha256, long Size);

/// <summary>
/// The release manifest (slice S1.53b, Build item 8): product, version, the source commit, the build time (the commit's time, so a rebuild of the same commit
/// writes the same manifest) and every file of the release folder with its checksum. Signed like an entitlement (S1.03 key tools: ECDSA P-256, SHA-256, IEEE P1363
/// signature over the canonical JSON), so a customer's operator can check before installing that the release is the vendor's and that no file was changed.
/// </summary>
public sealed record ReleaseManifest(string Product, string Version, string Commit, DateTimeOffset BuiltAt, IReadOnlyList<ReleaseFile> Files)
{
    /// <summary>The manifest's own file name in the release folder; it is never listed in itself.</summary>
    public const string FileName = "release-manifest.json";

    /// <summary>Lists every file of <paramref name="folder"/> (sub-folders included, the manifest itself left out) in ordinal path order.</summary>
    public static ReleaseManifest FromFolder(string folder, string product, string version, string commit, DateTimeOffset builtAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(product);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(commit);
        return new ReleaseManifest(product, version, commit, builtAt.ToUniversalTime(), [.. Scan(folder)]);
    }

    private static IEnumerable<ReleaseFile> Scan(string folder)
    {
        var root = Path.GetFullPath(folder);
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .Where(f => f.Relative != FileName)
            .OrderBy(f => f.Relative, StringComparer.Ordinal)
            .Select(f =>
            {
                using var stream = File.OpenRead(f.Full);
                return new ReleaseFile(f.Relative, Convert.ToHexStringLower(SHA256.HashData(stream)), new FileInfo(f.Full).Length);
            });
    }

    /// <summary>
    /// What differs between this manifest and <paramref name="folder"/>: a listed file missing or changed, or a file the manifest does not list. Empty when the
    /// folder is exactly the release.
    /// </summary>
    public IReadOnlyList<string> Check(string folder)
    {
        var actual = Scan(folder).ToDictionary(f => f.Path, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var file in Files)
        {
            if (!actual.Remove(file.Path, out var found))
            {
                problems.Add("missing: " + file.Path);
            }
            else if (found.Sha256 != file.Sha256 || found.Size != file.Size)
            {
                problems.Add("changed: " + file.Path);
            }
        }

        problems.AddRange(actual.Keys.Order(StringComparer.Ordinal).Select(p => "not in the release: " + p));
        return problems;
    }

    public JsonObject ToJson() => new()
    {
        ["product"] = Product,
        ["version"] = Version,
        ["commit"] = Commit,
        ["built_at"] = BuiltAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["files"] = new JsonArray([.. Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["sha256"] = f.Sha256, ["size"] = f.Size })]),
    };

    public static ReleaseManifest FromJson(JsonObject json)
    {
        ArgumentNullException.ThrowIfNull(json);
        string Text(JsonNode? n, string name) => n?.GetValue<string>() ?? throw new InvalidDataException($"The release manifest has no {name}.");
        var files = (json["files"] as JsonArray ?? throw new InvalidDataException("The release manifest has no files."))
            .Select(f => new ReleaseFile(Text(f?["path"], "path"), Text(f?["sha256"], "sha256"), f?["size"]?.GetValue<long>() ?? throw new InvalidDataException("A file has no size.")))
            .ToList();
        return new ReleaseManifest(Text(json["product"], "product"), Text(json["version"], "version"), Text(json["commit"], "commit"),
            DateTimeOffset.Parse(Text(json["built_at"], "built_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), files);
    }
}

/// <summary>A release manifest as the vendor publishes it: the manifest, the signing key's id and the signature; or unsigned (no key id) until it is signed.</summary>
public sealed record SignedRelease(ReleaseManifest Manifest, string? KeyId, byte[]? Signature)
{
    public bool IsSigned => KeyId is not null && Signature is not null;

    /// <summary>Signs with the vendor's private key (PEM), offline: never on a customer's machine.</summary>
    public static SignedRelease Sign(ReleaseManifest manifest, string keyId, string privateKeyPem)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        return new SignedRelease(manifest, keyId, key.SignData(CanonicalJson.Bytes(manifest.ToJson()), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    /// <summary>True when the signature is valid for the vendor's public key (PEM).</summary>
    public bool Verify(string publicKeyPem)
    {
        if (KeyId is null || Signature is not { } signature)
        {
            return false;
        }

        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        return key.VerifyData(CanonicalJson.Bytes(Manifest.ToJson()), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public string ToFileJson() => new JsonObject
    {
        ["manifest"] = Manifest.ToJson(),
        ["key_id"] = KeyId,
        ["signature"] = Signature is null ? null : Convert.ToBase64String(Signature),
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";

    public static SignedRelease Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("A release manifest file is a JSON object.");
        var manifest = ReleaseManifest.FromJson(root["manifest"] as JsonObject ?? throw new InvalidDataException("The release manifest file has no manifest."));
        var signature = root["signature"]?.GetValue<string>();
        return new SignedRelease(manifest, root["key_id"]?.GetValue<string>(), signature is null ? null : Convert.FromBase64String(signature));
    }
}
