using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Portable;

/// <summary>
/// The attached files of a copy of all data (slice G19, R-3370; FR-ADM-DAT-09): every clean version, byte for byte as it was stored, under <c>files/</c>, with an index. Who may take a file is asked of the
/// record it belongs to (<see cref="IAttachmentOwner"/>), exactly as at a download and for the person who asked for the copy; a sensitive file needs the sensitive right. Two locks: a kind of record that is
/// not on the reviewed list stays out, and so does a file whose record nobody answers for. A content that is gone or damaged is named, never passed over.
/// </summary>
internal sealed class PortableExportAttachments(IReadOnlyList<IAttachmentOwner> owners, IFileStore store, FileEncryption encryption)
{
    internal static readonly string[] IndexColumns =
    [
        "id", "owner_type", "owner_id", "company_id", "file_name", "content_type", "size_bytes", "sha256", "version_no", "previous_file_id", "document_type", "expires_on", "retention_until",
        "is_sensitive", "legal_hold", "is_archived", "uploaded_at", "uploaded_by", "path", "state",
    ];

    private const int IndexRows = 20_000;

    /// <summary>How many contents are fetched side by side, and how many bytes may be in memory for it at most (one file more at the end): a store on the network answers each in tens of milliseconds (R-3728).</summary>
    internal const int SideBySide = 8;
    private const long AheadBytes = 64L << 20;

    /// <summary>A file on its way into the copy: its content is being fetched, or <paramref name="State"/> says why it is not.</summary>
    private sealed record Coming(FileRow File, bool Sensitive, Task<(byte[]? Content, string? Problem)>? Content, string? State);

    /// <summary>What was written per kind of record, for the access log: only the sensitive ones are counted there.</summary>
    public Dictionary<string, int> Sensitive { get; } = new(StringComparer.Ordinal);

    /// <summary>Files written, bytes of them, and files whose content could not be given.</summary>
    public (int Files, long Bytes, int Lost) Written { get; private set; }

    /// <summary>What the manifest says is missing: kinds of record (<c>ownerType</c>) with the reason.</summary>
    public JsonArray Omitted { get; } = [];

    /// <summary>The files the copy should hold but cannot: named one by one.</summary>
    public JsonArray Lost { get; } = [];

    /// <summary>Read in the snapshot of the tables, so that rows and files are of one moment.</summary>
    public static Task<List<FileRow>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) =>
        Notifications.NotificationConsumer.ReadAsync(c, tx, $"""
            select {FileRows.Columns} from doc.files f where f.status <> 'deleted' and f.storage_key <> $1 and {PortableExportRules.FileRowsKept}
            order by f.owner_type, f.owner_id, f.created_at, f.id
            """, FileRows.Read, ct, FileStatuses.PurgedKey);

    /// <param name="files">The rows of the snapshot.</param>
    /// <param name="add">Puts one entry into the copy and answers its part.</param>
    /// <param name="index">Writes one piece of the index (rows as texts in the order of <see cref="IndexColumns"/>).</param>
    /// <param name="c">A connection of its own, to see whether a content that is gone was deleted since the snapshot.</param>
    /// <param name="ct">Stops the run.</param>
    public async Task WriteAsync(IReadOnlyList<FileRow> files, Func<string, byte[], Task<int>> add, Func<List<string?[]>, Task> index, NpgsqlConnection c, CancellationToken ct)
    {
        foreach (var (type, reason) in PortableExportRules.FileOwnersOut.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            // Said whether there are such files or not: that a person has a case is told to nobody (R-2844).
            Omitted.Add(new JsonObject { ["ownerType"] = type, ["reason"] = reason });
        }

        var rows = new List<string?[]>();
        var coming = new Queue<Coming>();
        using var fetching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await WriteAsync(files, add, index, c, rows, coming, fetching.Token).ConfigureAwait(false);
        }
        finally
        {
            await fetching.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(coming.Select(f => (Task?)f.Content ?? Task.CompletedTask)).ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    private async Task WriteAsync(IReadOnlyList<FileRow> files, Func<string, byte[], Task<int>> add, Func<List<string?[]>, Task> index, NpgsqlConnection c, List<string?[]> rows, Queue<Coming> coming, CancellationToken ct)
    {
        foreach (var kind in files.GroupBy(f => f.OwnerType, StringComparer.Ordinal))
        {
            if (PortableExportRules.FileOwnersOut.ContainsKey(kind.Key))
            {
                continue;
            }

            var found = PortableExportRules.FileOmitted(kind.Key) is null ? owners.Where(o => string.Equals(o.OwnerType, kind.Key, StringComparison.Ordinal)).ToList() : [];
            if (found.Count == 0)
            {
                Omitted.Add(new JsonObject { ["ownerType"] = kind.Key, ["reason"] = PortableExportRules.FileOmitted(kind.Key) ?? PortableExportRules.NoOwner });
                continue;
            }

            var owner = found[0];
            var always = found.Any(o => o is ISensitiveFilesOwner { FilesAreSensitive: true });
            var (given, refused, unowned, unclean) = (0, false, false, false);
            foreach (var record in kind.GroupBy(f => f.OwnerId))
            {
                ct.ThrowIfCancellationRequested();
                var access = await owner.AccessAsync(record.Key, ct).ConfigureAwait(false);
                if (access is null)
                {
                    unowned = true;
                    continue;
                }

                foreach (var file in record)
                {
                    var sensitive = file.IsSensitive || always;
                    if (!access.CanRead || (sensitive && !access.CanReadSensitive))
                    {
                        refused = true;
                        continue;
                    }

                    if (file.Status != FileStatuses.Clean)
                    {
                        unclean = true;
                        coming.Enqueue(new Coming(file, sensitive, null, PortableExportRules.NotClean));
                        continue;
                    }

                    // Who may take a file is asked one after the other; only the contents come side by side, and they are written in the order of the list.
                    while (coming.Count >= SideBySide || (coming.Count > 0 && coming.Sum(f => f.Content is null ? 0 : f.File.SizeBytes) + file.SizeBytes > AheadBytes))
                    {
                        given += await TakeAsync(coming, add, index, c, rows, ct).ConfigureAwait(false);
                    }

                    coming.Enqueue(new Coming(file, sensitive, ContentAsync(file, ct), null));
                }
            }

            while (coming.Count > 0)
            {
                given += await TakeAsync(coming, add, index, c, rows, ct).ConfigureAwait(false);
            }

            foreach (var (applies, reason) in new[] { (refused, PortableExportRules.NotReadable), (unowned, PortableExportRules.NoOwner), (unclean, PortableExportRules.NotClean) })
            {
                if (applies)
                {
                    var entry = new JsonObject { ["ownerType"] = kind.Key, ["reason"] = reason };
                    if (given > 0)
                    {
                        entry["files"] = "some";
                    }

                    Omitted.Add(entry);
                }
            }
        }

        if (Written is { Files: 0, Lost: > 0 })
        {
            throw new InvalidOperationException("None of the attached files could be read from the file store.");
        }

        if (rows.Count > 0 || Written.Files == 0)
        {
            await index(rows).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the file that is first in the row. Answers 1 when its content is in the copy.</summary>
    private async Task<int> TakeAsync(Queue<Coming> coming, Func<string, byte[], Task<int>> add, Func<List<string?[]>, Task> index, NpgsqlConnection c, List<string?[]> rows, CancellationToken ct)
    {
        var (file, sensitive, fetched, state) = coming.Peek();
        if (fetched is null)
        {
            rows.Add(Row(file, sensitive, null, state!));
            coming.Dequeue();
            return 0;
        }

        var (content, problem) = await fetched.ConfigureAwait(false);
        coming.Dequeue();
        if (content is null)
        {
            // Deleted while the copy was being made: it is no file of the customer any more.
            if (problem != PortableExportRules.Missing
                || await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.files where id = $1 and status <> 'deleted' and storage_key = $2)", ct, file.Id, file.StorageKey).ConfigureAwait(false))
            {
                rows.Add(Row(file, sensitive, null, problem!));
                Lost.Add(new JsonObject { ["id"] = file.Id.ToString("D"), ["ownerType"] = file.OwnerType, ["ownerId"] = file.OwnerId.ToString("D"), ["reason"] = problem });
                Written = (Written.Files, Written.Bytes, Written.Lost + 1);
            }

            return 0;
        }

        var path = PortableExportRules.FilePath(file.OwnerType, file.OwnerId, file.Id, file.FileName);
        await add(path, content).ConfigureAwait(false);
        rows.Add(Row(file, sensitive, path, "included"));
        Written = (Written.Files + 1, Written.Bytes + content.LongLength, Written.Lost);
        if (sensitive)
        {
            Sensitive[file.OwnerType] = Sensitive.GetValueOrDefault(file.OwnerType) + 1;
        }

        if (rows.Count >= IndexRows)
        {
            await index(rows).ConfigureAwait(false);
            rows.Clear();
        }

        return 1;
    }

    private async Task<(byte[]? Content, string? Problem)> ContentAsync(FileRow file, CancellationToken ct)
    {
        // A store that cannot be reached ends the copy: a copy without its files must not pass as one with a few lost ones.
        if (await store.GetAsync(file.StorageKey, ct).ConfigureAwait(false) is not { } stored)
        {
            return (null, PortableExportRules.Missing);
        }

        try
        {
            var content = await encryption.DecryptAsync(file.Id, stored, ct).ConfigureAwait(false);
            return FileValidation.Checksum(content) == file.Checksum ? (content, null) : (null, PortableExportRules.Damaged);
        }
        catch (CryptographicException)
        {
            return (null, PortableExportRules.Damaged);
        }
    }

    private static string?[] Row(FileRow f, bool sensitive, string? path, string state)
    {
        static string? Day(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Yes(bool value) => value ? "true" : "false";
        return
        [
            f.Id.ToString("D"), f.OwnerType, f.OwnerId.ToString("D"), f.CompanyId.ToString("D"), f.FileName, f.ContentType, f.SizeBytes.ToString(CultureInfo.InvariantCulture), f.Checksum, f.VersionNo.ToString(CultureInfo.InvariantCulture),
            f.PreviousFileId?.ToString("D"), f.DocumentType, Day(f.ExpiresOn), Day(f.RetentionUntil), Yes(sensitive), Yes(f.LegalHold), Yes(f.ArchivedAt is not null), f.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            f.CreatedBy.ToString("D"), path, state,
        ];
    }
}
