using System.Text;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Infrastructure.Documents;

namespace Erp.UnitTests.Documents;

/// <summary>The file store core of slice S1.11c1 (KRN-DOC-02, KRN-TEN-03): content checks, encryption and the folder store.</summary>
public sealed class FileStorageTests
{
    [Fact]
    public void S111c1_KRN_DOC_02_the_type_comes_from_the_content_not_the_name()
    {
        Assert.Equal("pdf", FileValidation.Detect("%PDF-1.7 rest"u8, "x.txt"));
        Assert.Equal("png", FileValidation.Detect(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "x.pdf"));
        Assert.Equal("jpeg", FileValidation.Detect(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "x.png"));
        Assert.Equal("word", FileValidation.Detect(new byte[] { 0x50, 0x4B, 3, 4 }, "letter.docx"));
        Assert.Null(FileValidation.Detect(new byte[] { 0x50, 0x4B, 3, 4 }, "tool.zip"));
        Assert.Null(FileValidation.Detect(new byte[] { 0x4D, 0x5A, 0x90, 0 }, "setup.pdf"));
        Assert.Equal("csv", FileValidation.Detect("a,b\n1,2\n"u8, "x.csv"));
        Assert.Equal("text", FileValidation.Detect("hello"u8, "x.bin"));
    }

    [Fact]
    public void S111c1_KRN_DOC_02_the_checksum_is_sha256_in_hex()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", FileValidation.Checksum("abc"u8));
    }

    [Fact]
    public async Task S111c1_KRN_TEN_03_a_file_encrypted_for_one_customer_cannot_be_read_with_another_customers_key_or_for_another_file()
    {
        var secrets = new MemorySecrets();
        await TenantFileKeys.EnsureAsync(secrets, "acme", TestContext.Current.CancellationToken);
        await TenantFileKeys.EnsureAsync(secrets, "globex", TestContext.Current.CancellationToken);
        var acme = new FileEncryption(new Tenant("acme"), secrets);
        var globex = new FileEncryption(new Tenant("globex"), secrets);
        var id = Guid.NewGuid();
        var plain = Encoding.UTF8.GetBytes("secret contract");
        var cipher = await acme.EncryptAsync(id, plain, TestContext.Current.CancellationToken);

        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(cipher), StringComparison.Ordinal);
        Assert.Equal(plain, await acme.DecryptAsync(id, cipher, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() => globex.DecryptAsync(id, cipher, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() => acme.DecryptAsync(Guid.NewGuid(), cipher, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task S111c1_KRN_DOC_02_the_folder_store_keeps_keys_inside_its_root()
    {
        var root = Path.Combine(Path.GetTempPath(), "erp-files-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalFolderFileStore(root);
            await store.PutAsync("tenants/acme/files/1", [1, 2, 3], TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 1, 2, 3 }, await store.GetAsync("tenants/acme/files/1", TestContext.Current.CancellationToken));
            Assert.True(await store.ExistsAsync("tenants/acme/files/1", TestContext.Current.CancellationToken));
            await store.DeleteAsync("tenants/acme/files/1", TestContext.Current.CancellationToken);
            Assert.Null(await store.GetAsync("tenants/acme/files/1", TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("../outside", TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task S111c1_KRN_DOC_02_review_finding_6_a_root_set_with_a_trailing_separator_still_accepts_its_own_keys()
    {
        var root = Path.Combine(Path.GetTempPath(), "erp-files-" + Guid.NewGuid().ToString("N")) + Path.DirectorySeparatorChar;
        try
        {
            var store = new LocalFolderFileStore(root);
            await store.PutAsync("tenants/acme/files/1", [7], TestContext.Current.CancellationToken);
            Assert.Equal(new byte[] { 7 }, await store.GetAsync("tenants/acme/files/1", TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("../outside", TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public async Task G19_R_3376_a_customers_folder_is_counted_and_destroyed_whole_and_a_store_that_is_not_there_is_not_empty()
    {
        var root = Path.Combine(Path.GetTempPath(), "erp-files-" + Guid.NewGuid().ToString("N"));
        var store = new LocalFolderFileStore(root);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => store.CountFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => store.HoldsCustomersAsync(TestContext.Current.CancellationToken));
        try
        {
            foreach (var key in new[] { "tenants/acme/files/1", "tenants/acme/uploads/x/0", "tenants/acme2/files/1", "tenants/acme-uat/files/1" })
            {
                await store.PutAsync(key, [1], TestContext.Current.CancellationToken);
            }

            Assert.Equal(2, await store.CountFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
            Assert.True(await store.HoldsCustomersAsync(TestContext.Current.CancellationToken));
            Assert.Equal(2, await store.DestroyFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
            Assert.Equal(0, await store.CountFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
            Assert.True(await store.ExistsAsync("tenants/acme2/files/1", TestContext.Current.CancellationToken));
            Assert.True(await store.ExistsAsync("tenants/acme-uat/files/1", TestContext.Current.CancellationToken));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.DestroyFolderAsync("tenants/acme", TestContext.Current.CancellationToken)); // without its end it would be a neighbour's too
            await Assert.ThrowsAnyAsync<ArgumentException>(() => store.DestroyFolderAsync("tenants/", TestContext.Current.CancellationToken)); // never everybody at once
            Directory.Delete(Path.Combine(root, "tenants"), true);
            Assert.False(await store.HoldsCustomersAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task G19_R_3376_in_a_bucket_every_version_and_every_delete_mark_of_the_folder_goes()
    {
        var client = System.Reflection.DispatchProxy.Create<Amazon.S3.IAmazonS3, VersionedBucket>();
        var bucket = (VersionedBucket)(object)client;
        bucket.Kept.AddRange([("tenants/acme/a", "1"), ("tenants/acme/a", "2"), ("tenants/acme/a", "mark"), ("tenants/acme/b", "1"), ("tenants/acme/c", "1"), ("tenants/acme2/a", "1")]);
        var store = new S3FileStore(client, "files");
        Assert.Equal(5, await store.CountFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
        Assert.Equal(5, await store.DestroyFolderAsync("tenants/acme/", TestContext.Current.CancellationToken));
        Assert.Equal([("tenants/acme2/a", "1")], bucket.Kept);
        Assert.True(await store.HoldsCustomersAsync(TestContext.Current.CancellationToken));
        bucket.Kept.Clear();
        Assert.False(await store.HoldsCustomersAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>A bucket that keeps old versions and answers two at a time; it knows the two calls the store may use here and refuses every other.</summary>
    public class VersionedBucket : System.Reflection.DispatchProxy
    {
        public List<(string Key, string Version)> Kept { get; } = [];

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            switch (args![0])
            {
                case Amazon.S3.Model.ListVersionsRequest list:
                    var rows = Kept.Where(k => k.Key.StartsWith(list.Prefix, StringComparison.Ordinal))
                        .Where(k => list.KeyMarker is null || string.CompareOrdinal(k.Key + "/" + k.Version, list.KeyMarker + "/" + list.VersionIdMarker) > 0).OrderBy(k => k.Key + "/" + k.Version, StringComparer.Ordinal).ToList();
                    var page = rows.Take(2).ToList();
                    return Task.FromResult(new Amazon.S3.Model.ListVersionsResponse
                    {
                        Versions = [.. page.Select(k => new Amazon.S3.Model.S3ObjectVersion { Key = k.Key, VersionId = k.Version, IsDeleteMarker = k.Version == "mark" })],
                        IsTruncated = rows.Count > 2, NextKeyMarker = page.LastOrDefault().Key, NextVersionIdMarker = page.LastOrDefault().Version,
                    });
                case Amazon.S3.Model.DeleteObjectRequest delete:
                    Assert.Equal(1, Kept.RemoveAll(k => k == (delete.Key, delete.VersionId)));
                    return Task.FromResult(new Amazon.S3.Model.DeleteObjectResponse());
                default:
                    throw new NotSupportedException(targetMethod!.Name);
            }
        }
    }

    [Fact]
    public void S111c1_KRN_DOC_02_review_finding_1_the_hosts_read_the_S3_settings_and_the_s3_choice_gives_the_S3_store()
    {
        var config = new Dictionary<string, string?>
        {
            ["Files:Store"] = "s3",
            ["Files:S3:Bucket"] = "erp-files",
            ["Files:S3:ServiceUrl"] = "http://127.0.0.1:9000",
            ["Files:S3:Region"] = "eu-central-1",
            ["Files:S3:AccessKeyId"] = "minio",
            ["Files:S3:SecretKeyRef"] = "files/s3-secret",
            ["Files:Scan:Host"] = "clamd",
            ["Files:Scan:Port"] = "3311",
        };
        var (store, scan, s3) = DocumentRegistration.HostSettings(key => config.GetValueOrDefault(key));
        Assert.Equal(new FileStoreOptions("s3", null), store);
        Assert.Equal(new VirusScanOptions("clamd", 3311), scan);
        Assert.Equal(new S3StoreOptions("erp-files", "http://127.0.0.1:9000", "eu-central-1", "minio", "files/s3-secret"), s3);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<ISecretStore>(services, new MemorySecrets());
        services.AddKernelDocuments(key => config.GetValueOrDefault(key));
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        Assert.IsType<S3FileStore>(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IFileStore>(provider));

        // Without settings the default stays the folder store, the scanner port 3310 and no S3 options.
        var (local, defaultScan, none) = DocumentRegistration.HostSettings(_ => null);
        Assert.Equal(new FileStoreOptions("local", null), local);
        Assert.Equal(new VirusScanOptions(null, 3310), defaultScan);
        Assert.Null(none);
    }

    private sealed class Tenant(string code) : ITenantContext
    {
        public bool IsResolved => true;

        public string TenantCode => code;

        public TenantAccessMode AccessMode => TenantAccessMode.Full;

        public IReadOnlySet<string> InstalledModules => new HashSet<string>();

        public string EnvironmentType => "production";
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = [];

        public Task<string?> GetAsync(string reference, CancellationToken cancellationToken) => Task.FromResult(_values.GetValueOrDefault(reference));

        public Task PutAsync(string reference, string value, CancellationToken cancellationToken)
        {
            _values[reference] = value;
            return Task.CompletedTask;
        }
    }
}
