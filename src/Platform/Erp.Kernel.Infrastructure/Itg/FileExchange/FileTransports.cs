using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.Itg;

namespace Erp.Kernel.Infrastructure.Itg.FileExchange;

/// <summary>A file in the exchanged folder: its plain name and its size.</summary>
public sealed record ExchangeEntry(string Name, long Size, DateTime ModifiedUtc);

/// <summary>
/// The folder or server refused or could not be reached. <see cref="Unreachable"/> says nothing answered, which the circuit breaker counts and a delivery is tried again for. The message is a localization
/// key, never an address, a path or the server's own words.
/// </summary>
public sealed class FileExchangeFaultException(string errorKey, bool unreachable = false) : Exception(errorKey)
{
    public const string NotConfigured = "errors.file_exchange.folder_not_configured";
    public const string FolderMissing = "errors.file_exchange.folder_missing";
    public const string FolderOutside = "errors.file_exchange.folder_invalid";
    public const string FileTooLarge = "errors.import.too_large";
    public const string FileChanging = "errors.file_exchange.file_changing";
    public const string Refused = "errors.file_exchange.refused";
    public const string ServerNotSet = "errors.file_exchange.server_not_set";
    public const string ServerUnreachable = "errors.file_exchange.server_unreachable";
    public const string HostKeyChanged = "errors.file_exchange.host_key_changed";
    public const string SignInRefused = "errors.file_exchange.sign_in_refused";
    public const string ServerPaused = "errors.file_exchange.server_paused";
    public const string BlockedInCopy = "errors.file_exchange.blocked_in_copy";

    public string ErrorKey { get; } = errorKey;

    public bool Unreachable { get; } = unreachable;
}

/// <summary>One opened folder, shared or on an SFTP server. Names are plain names inside it; nothing outside it is reachable.</summary>
public interface IExchangeFolder : IAsyncDisposable
{
    Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The whole content; refused when it is larger than allowed or changed while it was read (its sender is still writing).</summary>
    Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken);

    /// <summary>Moves a file into the folder's archive under a new name; it never replaces one.</summary>
    Task ArchiveAsync(string name, string archiveName, CancellationToken cancellationToken);

    /// <summary>Writes a file under a temporary name and gives it its final name when it is complete. A file that already has this name and size is this run's own earlier delivery.</summary>
    Task DeliverAsync(string name, byte[] content, CancellationToken cancellationToken);
}

/// <summary>Host setting <c>FileExchange:Root</c>: the folder that holds one folder per customer. Null when this installation offers no shared folder.</summary>
public sealed record FileExchangeOptions(string? Root)
{
    public static FileExchangeOptions None { get; } = new((string?)null);

    public static FileExchangeOptions From(Func<string, string?> setting)
    {
        ArgumentNullException.ThrowIfNull(setting);
        var root = setting("FileExchange:Root")?.Trim();
        if (string.IsNullOrEmpty(root))
        {
            return None;
        }

        return Path.IsPathFullyQualified(root) ? new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))
            : throw new InvalidOperationException("FileExchange:Root must be a full path (docs/runbooks/file-exchange.md).");
    }
}

/// <summary>
/// The shared folder (R-2071): <c>FileExchange:Root/&lt;customer&gt;/&lt;folder&gt;</c>. The operator makes the customer's folder; the product never makes it, so a wrong setting is noticed. Every part of the path below the root
/// is checked for links at each opening, and a file that is a link is never read, so nothing in the folder can lead out of it.
/// </summary>
public sealed class SharedFolders(FileExchangeOptions options, ITenantContext tenant)
{
    public bool Configured => options.Root is not null;

    public IExchangeFolder Open(string folder)
    {
        if (options.Root is not { } root)
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.NotConfigured);
        }

        if (FileExchangeRules.Folder(folder) is not { } clean || !FileExchangeRules.IsSegment(tenant.TenantCode))
        {
            throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
        }

        var path = root;
        foreach (var part in new[] { tenant.TenantCode }.Concat(clean.Split('/', StringSplitOptions.RemoveEmptyEntries)))
        {
            path = Path.Combine(path, part);
            var info = new DirectoryInfo(path);
            if (!info.Exists)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FolderMissing);
            }

            if (IsLink(info))
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
            }
        }

        return new Folder(path);
    }

    private static bool IsLink(FileSystemInfo info) => info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private sealed class Folder(string path) : IExchangeFolder
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken) => Guarded<IReadOnlyList<ExchangeEntry>>(() =>
            Task.FromResult<IReadOnlyList<ExchangeEntry>>([.. new DirectoryInfo(path).EnumerateFiles().Where(f => !IsLink(f)).Select(Entry)]));

        public Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            var file = Find(entry.Name);
            if (file.Length > maxBytes)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileTooLarge);
            }

            byte[] content;
            await using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                content = await FileContents.ReadAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
            }

            var after = Entry(Find(entry.Name));
            return after == entry && content.LongLength == entry.Size ? content : throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
        });

        public Task ArchiveAsync(string name, string archiveName, CancellationToken cancellationToken) => Guarded(() =>
        {
            var archive = new DirectoryInfo(Path.Combine(path, FileExchangeRules.ArchiveFolder));
            if (archive.Exists && IsLink(archive))
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
            }

            archive.Create();
            Find(name).MoveTo(Path.Combine(archive.FullName, Plain(archiveName)), overwrite: false);
            return Task.FromResult(true);
        });

        public Task DeliverAsync(string name, byte[] content, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(content);
            var target = new FileInfo(Path.Combine(path, Plain(name)));
            if (target.Exists)
            {
                return !IsLink(target) && target.Length == content.LongLength ? true : throw new FileExchangeFaultException(FileExchangeFaultException.Refused);
            }

            var temporary = new FileInfo(target.FullName + ".part");
            if (temporary.Exists)
            {
                temporary.Delete(); // an earlier try of this run stopped half way (deleting a link removes the link, never its target)
            }

            await using (var stream = new FileStream(temporary.FullName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporary.FullName, target.FullName, overwrite: false);
            return true;
        });

        private static ExchangeEntry Entry(FileInfo file) => new(file.Name, file.Length, file.LastWriteTimeUtc);

        private FileInfo Find(string name)
        {
            var file = new FileInfo(Path.Combine(path, Plain(name)));
            return !file.Exists ? throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging) : IsLink(file) ? throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside) : file;
        }

        private static string Plain(string name) => FileExchangeRules.IsSegment(name) ? name : throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);

        private static async Task<T> Guarded<T>(Func<Task<T>> action)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.Refused); // never the message: it names the server's path
            }
        }
    }
}

internal static class FileContents
{
    /// <summary>Reads to the end, never more than allowed: the size a server states is not trusted.</summary>
    public static async Task<byte[]> ReadAsync(Stream stream, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileTooLarge);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
