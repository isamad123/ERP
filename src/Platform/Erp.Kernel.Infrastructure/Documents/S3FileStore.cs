using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Host settings of the S3-compatible store (<c>Files:S3:*</c>): bucket, optional <c>ServiceUrl</c> (a compatible store such as
/// MinIO or a company's own object store), region, the access key id and the secret-store reference of the secret key.
/// </summary>
public sealed record S3StoreOptions(string Bucket, string? ServiceUrl, string? Region, string? AccessKeyId, string? SecretKeyRef);

/// <summary>
/// The S3-compatible file store (slice S1.11c1; KRN-DOC-02, ruling Q20), for the SaaS deployment. Contents arrive encrypted with
/// the customer's file key, so the bucket never holds readable content; keys carry the customer's prefix.
/// </summary>
public sealed class S3FileStore(IAmazonS3 client, string bucket) : IFileStore
{
    public async Task PutAsync(string key, byte[] content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var stream = new MemoryStream(content, writable: false);
        await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = stream, AutoCloseStream = false }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetObjectAsync(bucket, key, cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => client.DeleteObjectAsync(bucket, key, cancellationToken);

    public async Task DeleteFolderAsync(string folder, CancellationToken cancellationToken)
    {
        FileFolders.Check(folder);
        string? next = null;
        do
        {
            var page = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = folder, ContinuationToken = next }, cancellationToken).ConfigureAwait(false);
            foreach (var found in page.S3Objects ?? [])
            {
                await client.DeleteObjectAsync(bucket, found.Key, cancellationToken).ConfigureAwait(false);
            }

            next = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (next is not null);
    }

    /// <summary>Every version of every object: a bucket that keeps old versions would otherwise keep a customer's files after they were removed.</summary>
    private async IAsyncEnumerable<(string Key, string? Version)> VersionsAsync(string folder, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        FileFolders.Check(folder);
        string? key = null, version = null;
        bool more;
        do
        {
            var page = await client.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = folder, KeyMarker = key, VersionIdMarker = version }, cancellationToken).ConfigureAwait(false);
            foreach (var found in page.Versions ?? [])
            {
                yield return (found.Key, found.VersionId);
            }

            (key, version, more) = (page.NextKeyMarker, page.NextVersionIdMarker, page.IsTruncated == true);
        }
        while (more);
    }

    public async Task<long> CountFolderAsync(string folder, CancellationToken cancellationToken)
    {
        var count = 0L;
        await foreach (var _ in VersionsAsync(folder, cancellationToken).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }

    public async Task<bool> HoldsCustomersAsync(CancellationToken cancellationToken) =>
        (await client.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket, Prefix = FileFolders.Customers, MaxKeys = 1 }, cancellationToken).ConfigureAwait(false)).Versions is { Count: > 0 };

    public async Task<long> DestroyFolderAsync(string folder, CancellationToken cancellationToken)
    {
        var count = 0L;
        await foreach (var (key, version) in VersionsAsync(folder, cancellationToken).ConfigureAwait(false))
        {
            await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key, VersionId = version }, cancellationToken).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await client.GetObjectMetadataAsync(bucket, key, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }
}
