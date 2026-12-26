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
    public const string NotMoved = "errors.file_exchange.not_moved";

    public string ErrorKey { get; } = errorKey;

    public bool Unreachable { get; } = unreachable;
}

/// <summary>One opened folder, shared or on an SFTP server. Names are plain names inside it; nothing outside it is reachable.</summary>
public interface IExchangeFolder : IAsyncDisposable
{
    /// <summary>The regular files; never a link, a pipe or a device.</summary>
    Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Makes the archive when it is missing, so a folder without one is noticed before anything is taken.</summary>
    Task PrepareArchiveAsync(CancellationToken cancellationToken);

    /// <summary>Renames a waiting file in one step, so nobody else takes it and its sender's next file is another one. Throws <see cref="FileExchangeFaultException.FileChanging"/> when it is gone.</summary>
    Task<ExchangeEntry> RenameAsync(string name, string newName, CancellationToken cancellationToken);

    /// <summary>The whole content; refused when it is larger than allowed or changed while it was read (its sender is still writing).</summary>
    Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken);

    /// <summary>Moves a file into the folder's archive under a new name; it never replaces one. Refused when the file is no longer the one that was read.</summary>
    Task ArchiveAsync(ExchangeEntry entry, string archiveName, CancellationToken cancellationToken);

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
/// is checked for links directly before each operation, and an opened file is asked where it really is before a byte is read or written. What remains is the moment between a check and a rename, so
/// people who write into the folder must not be able to make links there (docs/runbooks/file-exchange.md).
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

        var opened = new Folder(root, [tenant.TenantCode, .. clean.Split('/', StringSplitOptions.RemoveEmptyEntries)]);
        opened.Checked();
        return opened;
    }

    private static bool IsLink(FileSystemInfo info) => info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private sealed class Folder(string root, string[] parts) : IExchangeFolder
    {
        /// <summary>The folder's path, after every part of it below the root was seen to be a real folder just now.</summary>
        public string Checked()
        {
            var path = root;
            foreach (var part in parts)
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

            return path;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<IReadOnlyList<ExchangeEntry>> ListAsync(CancellationToken cancellationToken) => Guarded<IReadOnlyList<ExchangeEntry>>(() =>
        {
            List<ExchangeEntry> list = [.. new DirectoryInfo(Checked()).EnumerateFiles().Where(f => !IsLink(f)).Select(Entry)];
            Checked(); // still the same folder, else the names are not ours
            return Task.FromResult<IReadOnlyList<ExchangeEntry>>(list);
        });

        public Task PrepareArchiveAsync(CancellationToken cancellationToken) => Guarded(() => Task.FromResult(Archive()));

        public Task<ExchangeEntry> RenameAsync(string name, string newName, CancellationToken cancellationToken) => Guarded(() =>
        {
            var target = Path.Combine(Checked(), Plain(newName));
            try
            {
                Find(name).MoveTo(target, overwrite: false);
            }
            catch (FileNotFoundException)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging); // another exchange or its sender was faster
            }

            return Task.FromResult(Entry(Find(newName)));
        });

        public Task<byte[]> ReadAsync(ExchangeEntry entry, long maxBytes, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            var file = Find(entry.Name);
            if (Entry(file) != entry)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
            }

            if (file.Length > maxBytes)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileTooLarge);
            }

            if (file.Length == 0)
            {
                return []; // never opened: a pipe or a device shows no size either, and opening one waits for ever
            }

            byte[] content;
            await using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Inside(stream, entry.Name);
                content = await FileContents.ReadAsync(stream, maxBytes, cancellationToken).ConfigureAwait(false);
            }

            return Entry(Find(entry.Name)) == entry && content.LongLength == entry.Size ? content : throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
        });

        public Task ArchiveAsync(ExchangeEntry entry, string archiveName, CancellationToken cancellationToken) => Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(entry);
            var archive = Archive();
            var file = Find(entry.Name);
            if (Entry(file) != entry)
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FileChanging);
            }

            file.MoveTo(Path.Combine(archive, Plain(archiveName)), overwrite: false);
            return Task.FromResult(true);
        });

        public Task DeliverAsync(string name, byte[] content, CancellationToken cancellationToken) => Guarded(async () =>
        {
            ArgumentNullException.ThrowIfNull(content);
            var target = new FileInfo(Path.Combine(Checked(), Plain(name)));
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
                Inside(stream, temporary.Name);
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            Checked();
            File.Move(temporary.FullName, target.FullName, overwrite: false);
            return true;
        });

        private string Archive()
        {
            var archive = new DirectoryInfo(Path.Combine(Checked(), FileExchangeRules.ArchiveFolder));
            if (archive.Exists && IsLink(archive))
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
            }

            archive.Create();
            return archive.FullName;
        }

        /// <summary>
        /// Asks the opened file itself where it is (Linux), so a folder that was swapped for a link between the check and the opening is noticed before a byte is read or written; elsewhere the path is checked again.
        /// </summary>
        private void Inside(FileStream stream, string name)
        {
            Checked();
            var opened = $"/proc/self/fd/{stream.SafeFileHandle.DangerousGetHandle()}";
            if (OperatingSystem.IsLinux() && new FileInfo(opened).LinkTarget is { } real && !real.EndsWith("/" + string.Join('/', parts) + "/" + name, StringComparison.Ordinal))
            {
                throw new FileExchangeFaultException(FileExchangeFaultException.FolderOutside);
            }
        }

        private static ExchangeEntry Entry(FileInfo file) => new(file.Name, file.Length, file.LastWriteTimeUtc);

        private FileInfo Find(string name)
        {
            var file = new FileInfo(Path.Combine(Checked(), Plain(name)));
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
