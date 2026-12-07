using System.Security.Cryptography;
using Erp.Kernel.Infrastructure.ControlPlane.Releases;

namespace Erp.UnitTests.ControlPlane;

/// <summary>The signed release manifest of slice S1.53b (Build item 8): every file listed with its checksum, signed with the S1.03 key tools, any change found.</summary>
public sealed class ReleaseManifestTests : IDisposable
{
    private static readonly DateTimeOffset BuiltAt = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "erp-release-test-" + Guid.NewGuid().ToString("N"));

    public ReleaseManifestTests()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "api"));
        Directory.CreateDirectory(Path.Combine(_folder, "web", "assets"));
        File.WriteAllText(Path.Combine(_folder, "api", "Erp.Host.Api.dll"), "api build");
        File.WriteAllText(Path.Combine(_folder, "web", "index.html"), "<!doctype html>");
        File.WriteAllText(Path.Combine(_folder, "web", "assets", "app.js"), "console.log(1)");
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static (string Private, string Public) Key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    [Fact]
    public void S153b_a_release_manifest_lists_every_file_in_order_and_reads_back_the_same()
    {
        var manifest = ReleaseManifest.FromFolder(_folder, "erp", "1.0.0", "abc123", BuiltAt);
        Assert.Equal(["api/Erp.Host.Api.dll", "web/assets/app.js", "web/index.html"], manifest.Files.Select(f => f.Path));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("api build"u8)), manifest.Files[0].Sha256);
        var again = SignedRelease.Parse(new SignedRelease(manifest, null, null).ToFileJson());
        Assert.False(again.IsSigned);
        Assert.Equal(manifest.ToJson().ToJsonString(), again.Manifest.ToJson().ToJsonString());

        // The manifest file itself is never listed, so writing it into the folder changes nothing.
        File.WriteAllText(Path.Combine(_folder, ReleaseManifest.FileName), "{}");
        Assert.Empty(manifest.Check(_folder));
        Assert.Equal(manifest.ToJson().ToJsonString(), ReleaseManifest.FromFolder(_folder, "erp", "1.0.0", "abc123", BuiltAt).ToJson().ToJsonString());
    }

    [Fact]
    public void S153b_a_signed_release_verifies_with_the_vendor_key_only_and_any_changed_missing_or_added_file_is_named()
    {
        var (privateKey, publicKey) = Key();
        var signed = SignedRelease.Sign(ReleaseManifest.FromFolder(_folder, "erp", "1.0.0", "abc123", BuiltAt), "rel-2026-1", privateKey);
        var read = SignedRelease.Parse(signed.ToFileJson());
        Assert.True(read.Verify(publicKey));
        Assert.False(read.Verify(Key().Public));

        // A manifest changed after signing no longer verifies.
        var forged = read with { Manifest = read.Manifest with { Version = "1.0.1" } };
        Assert.False(forged.Verify(publicKey));

        File.WriteAllText(Path.Combine(_folder, "web", "index.html"), "<!doctype html><script src=//evil>");
        File.Delete(Path.Combine(_folder, "web", "assets", "app.js"));
        File.WriteAllText(Path.Combine(_folder, "api", "extra.dll"), "x");
        Assert.Equal(["missing: web/assets/app.js", "changed: web/index.html", "not in the release: api/extra.dll"], read.Manifest.Check(_folder)); // in the manifest's path order, then the unknown files
    }
}
