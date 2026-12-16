using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Audit;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Audit;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// What one run did: the job archives and verifies (<paramref name="Archived"/>, <paramref name="Ready"/> months verified and waiting for the operator, <paramref name="Reverified"/>
/// removed months checked again); the operator command <c>audit archive-drop</c> removes verified months from the live log (<paramref name="Dropped"/>).
/// </summary>
public sealed record AuditArchiveRun(int Archived, int Dropped, IReadOnlyList<string> Messages, int Ready = 0, int Reverified = 0);

/// <summary>
/// Archival of the audit log (FR-KRN-AUD-05; slice S1.74a, R-1268). Whole months older than <c>aud.retention.live_months</c> are written, oldest first, to an archive
/// file in the customer's file store (the rows as stored, with their hashes; gzip; encrypted with the customer's file key; a <c>doc.files</c> row on legal hold so no
/// retention ever deletes it), recorded in <c>aud.archives</c>, verified against the rows' own hashes, the links between them, the day anchors and the control-plane copies
/// of the anchors. The job never removes a month (review S1.74a1 H1): the partition is dropped only by the operator command <c>audit archive-drop</c> on the database
/// owner's login (<see cref="DropAsync"/>, which verifies each file again first), through <c>aud.drop_archived_partition</c>, which only the owner may run and which
/// refuses unless the archive is a day old, verified, and the live rows are exactly the archived ones, and records a critical security event. Removed months are verified
/// again on a schedule (<see cref="ReverifyDays"/>); a failure is a critical security event and the chain check reports the month.
/// The database keeps the last 12 months live whatever the setting (<c>ck_archives_floor</c>) and the order oldest first (<c>ck_archives_order</c>).
/// The change log's hash chain is not changed: the first live row still links to the last archived one, and <see cref="ChainVerifier"/> takes that hash from the archive.
/// </summary>
public sealed class AuditArchives(ITenantConnectionProvider tenant, ITenantContext tenantContext, IClock clock, IFileStore store, FileEncryption encryption, ControlPlaneOptions controlPlane) : IAuditArchives
{
    public const string Format = "erp.audit-archive/1";
    public const string OwnerType = "aud.archives";
    public const string ChangeLog = "change_log";
    public const string AccessLog = "access_log";

    /// <summary>The floor the database enforces too: a month that ended less than this many months ago stays live.</summary>
    public const int MinimumLiveMonths = 12;

    public const string FileChanged = "file_changed";
    public const string FileMissing = "file_missing";
    public const string RowChanged = "row_changed";
    public const string LinkBroken = "link_broken";
    public const string CountMismatch = "count_mismatch";
    public const string AnchorMismatch = "anchor_mismatch";
    public const string ControlPlaneMismatch = "control_plane_mismatch";
    public const string ChainStart = "chain_start_mismatch";

    /// <summary>A removed month's archive is verified again when its last check is older than this (review S1.74a1 H1).</summary>
    public const int ReverifyDays = 30;

    /// <summary>At most this many removed months are verified again per run of the job.</summary>
    public const int ReverifyPerRun = 3;

    public const string DroppedEvent = "aud.archive_dropped";
    public const string UnverifiedEvent = "aud.archive_unverified";

    private static readonly string[] Tables = [ChangeLog, AccessLog];
    private static readonly byte[] Genesis = new byte[32];
    private const string Utc = "'YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"'";

    /// <summary>
    /// The job: archives and verifies every month that is due, oldest first, for both audit tables (one month that cannot be verified stops its table), then verifies again
    /// the removed months whose last check is older than <see cref="ReverifyDays"/>. It never removes a month from the live log.
    /// </summary>
    public async Task<AuditArchiveRun> RunAsync(Guid actor, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var settings = await SettingsStore.ResolveAsync(c, null, [KernelSettingKeys.AudRetentionLiveMonths], null, null, today, cancellationToken).ConfigureAwait(false);
        var live = settings.TryGetValue(KernelSettingKeys.AudRetentionLiveMonths, out var s) && s.Value.ValueKind == JsonValueKind.Number && s.Value.TryGetInt32(out var m) ? m : 120;
        live = Math.Max(live, MinimumLiveMonths);
        var firstLive = new DateOnly(today.Year, today.Month, 1).AddMonths(-live);
        var archived = 0;
        var ready = 0;
        var messages = new List<string>();
        foreach (var table in Tables)
        {
            foreach (var month in await PartitionMonthsAsync(c, table, cancellationToken).ConfigureAwait(false))
            {
                if (month >= firstLive)
                {
                    break;
                }

                var existing = await FindAsync(c, table, month, cancellationToken).ConfigureAwait(false);
                Guid id;
                if (existing is null)
                {
                    id = await ArchiveMonthAsync(c, table, month, actor, cancellationToken).ConfigureAwait(false);
                    archived++;
                }
                else if (existing.DroppedAt is not null)
                {
                    continue;
                }
                else
                {
                    id = existing.Id;
                }

                var check = await VerifyAsync(id, cancellationToken).ConfigureAwait(false);
                if (!check.Ok)
                {
                    messages.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {month:yyyy-MM}: archive not verified ({string.Join(", ", check.Problems)}); the month stays live"));
                    break;
                }

                ready++;
                messages.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {month:yyyy-MM}: archived and verified; it stays live until an operator removes it (audit archive-drop)"));
            }
        }

        // Removed months: their archive is the only copy, so it is checked again on a schedule (review S1.74a1 H1); a failure is a critical security event (VerifyAsync).
        var reverified = 0;
        foreach (var id in await DueForReverificationAsync(c, now, cancellationToken).ConfigureAwait(false))
        {
            var check = await VerifyAsync(id, cancellationToken).ConfigureAwait(false);
            reverified++;
            if (!check.Ok)
            {
                messages.Add(string.Create(CultureInfo.InvariantCulture, $"archive {id}: a removed month no longer verifies ({string.Join(", ", check.Problems)})"));
            }
        }

        return new AuditArchiveRun(archived, 0, messages, ready, reverified);
    }

    /// <summary>
    /// The operator's removal of archived months from the live log (command <c>audit archive-drop</c>; review S1.74a1 H1). Runs only on the database owner's login, since
    /// <c>aud.drop_archived_partition</c> is the owner's alone: for each table, oldest first, every archived month still live is verified again here, from its file, and
    /// only then dropped; the database refuses an archive younger than a day, unverified, or whose live rows differ, and records a critical security event for each drop.
    /// The first month that does not verify or is refused stops its table.
    /// </summary>
    public async Task<AuditArchiveRun> DropAsync(Guid by, string actor, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var dropped = 0;
        var messages = new List<string>();
        foreach (var table in Tables)
        {
            var waiting = new List<(Guid Id, DateOnly Month)>();
            await using (var command = new NpgsqlCommand("select id, month from aud.archives where table_name = $1 and dropped_at is null order by month", c))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = table });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    waiting.Add((reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1)));
                }
            }

            foreach (var (id, month) in waiting)
            {
                var check = await VerifyAsync(id, cancellationToken).ConfigureAwait(false);
                if (!check.Ok)
                {
                    messages.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {month:yyyy-MM}: archive not verified ({string.Join(", ", check.Problems)}); the month stays live"));
                    break;
                }

                try
                {
                    var rows = await IdentityDb.ScalarAsync<long>(c, null, "select aud.drop_archived_partition($1, $2, $3, $4, $5)", cancellationToken,
                        table, month, by, actor, Guid.CreateVersion7(clock.UtcNow)).ConfigureAwait(false);
                    dropped++;
                    messages.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {month:yyyy-MM}: {rows} row(s) verified again and removed from the live log"));
                }
                catch (PostgresException e) when (e.ConstraintName == "ck_archives_drop")
                {
                    messages.Add(string.Create(CultureInfo.InvariantCulture, $"{table} {month:yyyy-MM}: not removed ({e.MessageText})"));
                    break;
                }
            }
        }

        return new AuditArchiveRun(0, dropped, messages);
    }

    private static async Task<IReadOnlyList<Guid>> DueForReverificationAsync(NpgsqlConnection c, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var due = new List<Guid>();
        await using var command = new NpgsqlCommand("""
            select id from aud.archives
            where dropped_at is not null and coalesce((verification ->> 'at')::timestamptz, verified_at, archived_at) < $1
            order by coalesce((verification ->> 'at')::timestamptz, verified_at, archived_at), month limit $2
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = now.AddDays(-ReverifyDays) });
        command.Parameters.Add(new NpgsqlParameter { Value = ReverifyPerRun });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            due.Add(reader.GetGuid(0));
        }

        return due;
    }

    /// <summary>Every archive, newest month first.</summary>
    public async Task<IReadOnlyList<AuditArchiveView>> ListAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select id, table_name, month, row_count, archived_at, verified_at, verification::text, dropped_at from aud.archives order by month desc, table_name
            """, c);
        var list = new List<AuditArchiveView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AuditArchiveView(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetInt64(3), reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(6) ? null : JsonDocument.Parse(reader.GetString(6)).RootElement.Clone(),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return list;
    }

    /// <summary>
    /// Verifies one archive file and records the result: the file's checksum, every row's hash and its link to the row before (the first to the last archived row of
    /// the months before, or the start of the chain), the count, and each day's last row against the customer's anchor and the control-plane copy. Can be repeated at any time.
    /// </summary>
    public async Task<AuditArchiveCheck> VerifyAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var row = await RowAsync(c, id, cancellationToken).ConfigureAwait(false) ?? throw new AuditArchiveException("errors.audit.archive_not_found", 404);
        var problems = new List<string>();
        long checkedRows = 0;
        var content = await ReadFileAsync(c, row, cancellationToken).ConfigureAwait(false);
        if (content is null)
        {
            problems.Add(FileMissing);
        }
        else if (!SHA256.HashData(content).AsSpan().SequenceEqual(row.Sha256))
        {
            problems.Add(FileChanged);
        }
        else
        {
            checkedRows = row.Table == ChangeLog
                ? await CheckChainAsync(c, row, content, problems, cancellationToken).ConfigureAwait(false)
                : CountLines(content, row, problems);
        }

        var ok = problems.Count == 0;
        var result = new JsonObject
        {
            ["rows_checked"] = checkedRows,
            ["problems"] = new JsonArray([.. problems.Distinct(StringComparer.Ordinal).Select(p => (JsonNode)p)]),
        };
        var now = clock.UtcNow;
        await IdentityDb.ScalarAsync<bool>(c, null, "select aud.mark_archive_verified($1, $2, $3::jsonb, $4)", cancellationToken, id, ok, result.ToJsonString(), now).ConfigureAwait(false);
        if (!ok && row.DroppedAt is not null)
        {
            // The archive is the only copy of a removed month (review S1.74a1 H1): a failure is critical and stays in the append-only security events.
            await AuditDb.AppendSecurityEventAsync(c, null, new SecurityEventRecord(now, UnverifiedEvent, "system", row.Table + ":" + row.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                Severities.Critical, new JsonObject { ["archive_id"] = id.ToString(), ["problems"] = new JsonArray([.. problems.Distinct(StringComparer.Ordinal).Select(p => (JsonNode)p)]) },
                Erp.Kernel.Infrastructure.ControlPlane.Provisioning.BaselineSeed.SystemUserId), cancellationToken).ConfigureAwait(false);
        }

        return new AuditArchiveCheck(id, ok, checkedRows, [.. problems.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>The last hash of the newest archived change-log month before <paramref name="before"/> that held rows, or null (the chain then starts at its genesis).</summary>
    public static async Task<byte[]?> ArchivedHeadBeforeAsync(NpgsqlConnection connection, DateTimeOffset before, CancellationToken cancellationToken, bool removedOnly = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // The chain check takes the head only from a month actually removed (review S1.74a1 H1): an archive row alone never stands in for live rows.
        await using var command = new NpgsqlCommand("select last_hash from aud.archives where table_name = 'change_log' and last_hash is not null and month < $1"
            + (removedOnly ? " and dropped_at is not null" : string.Empty) + " order by month desc limit 1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = DateOnly.FromDateTime(before.UtcDateTime) });
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[];
    }

    /// <summary>The removed change-log months whose archive's latest verification did not succeed (review S1.74a1 H1: the chain check reports them).</summary>
    public static async Task<IReadOnlyList<DateOnly>> UnverifiedRemovedMonthsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("""
            select month from aud.archives
            where table_name = 'change_log' and dropped_at is not null and coalesce((verification ->> 'ok')::boolean, false) is not true order by month
            """, connection);
        var months = new List<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            months.Add(reader.GetFieldValue<DateOnly>(0));
        }

        return months;
    }

    /// <summary>The first days of the change-log months whose partition was dropped after archival (their anchors are verified with the archive).</summary>
    public static async Task<IReadOnlySet<DateOnly>> DroppedMonthsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand("select month from aud.archives where table_name = 'change_log' and dropped_at is not null", connection);
        var set = new HashSet<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            set.Add(reader.GetFieldValue<DateOnly>(0));
        }

        return set;
    }

    // ------------------------------------------------------------------ archiving one month

    private async Task<Guid> ArchiveMonthAsync(NpgsqlConnection c, string table, DateOnly month, Guid actor, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var id = Guid.CreateVersion7(now);
        var start = new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddMonths(1);
        byte[]? first = null;
        byte[]? last = null;
        long rows = 0;
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        await using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
        {
            await writer.WriteLineAsync(new JsonObject { ["format"] = Format, ["table"] = table, ["month"] = month.ToString("yyyy-MM", CultureInfo.InvariantCulture) }.ToJsonString()).ConfigureAwait(false);
            if (table == ChangeLog)
            {
                await using var command = new NpgsqlCommand(ChainRowsSql, c);
                command.Parameters.Add(new NpgsqlParameter { Value = start });
                command.Parameters.Add(new NpgsqlParameter { Value = end });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var prev = (byte[])reader.GetValue(0);
                    var hash = (byte[])reader.GetValue(1);
                    first ??= prev;
                    last = hash;
                    var values = new JsonArray();
                    for (var i = 2; i <= 16; i++)
                    {
                        values.Add(reader.IsDBNull(i) ? null : JsonValue.Create(reader.GetString(i)));
                    }

                    await writer.WriteLineAsync(new JsonObject { ["prev"] = Convert.ToBase64String(prev), ["hash"] = Convert.ToBase64String(hash), ["v"] = values }.ToJsonString()).ConfigureAwait(false);
                    rows++;
                }
            }
            else
            {
                await using var command = new NpgsqlCommand("select to_jsonb(a)::text from aud.access_log a where a.occurred_at >= $1 and a.occurred_at < $2 order by a.occurred_at, a.id", c);
                command.Parameters.Add(new NpgsqlParameter { Value = start });
                command.Parameters.Add(new NpgsqlParameter { Value = end });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    await writer.WriteLineAsync(reader.GetString(0)).ConfigureAwait(false);
                    rows++;
                }
            }
        }

        var content = buffer.ToArray();
        var fileId = await StoreAsync(c, id, table, month, content, actor, now, cancellationToken).ConfigureAwait(false);
        await IdentityDb.ScalarAsync<Guid>(c, null, "select aud.record_archive($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)", cancellationToken,
            id, table, month, rows, (object?)first ?? DBNull.Value, (object?)last ?? DBNull.Value, fileId, SHA256.HashData(content), now, actor).ConfigureAwait(false);
        return id;
    }

    private static readonly string ChainRowsSql = $"""
        select c.prev_hash, c.row_hash,
               c.id::text, to_char(c.occurred_at at time zone 'UTC', {Utc}), c.actor_user_id::text, c.actor_kind, c.entity_type, c.entity_id::text,
               c.company_id::text, c.action, c.changes::text, c.subject_person_id::text, c.correlation_id::text, c.ip_address::text, c.source,
               to_char(c.created_at at time zone 'UTC', {Utc}), c.created_by::text
        from aud.change_log c where c.occurred_at >= $1 and c.occurred_at < $2 order by c.occurred_at, c.id
        """;

    private async Task<Guid> StoreAsync(NpgsqlConnection c, Guid archiveId, string table, DateOnly month, byte[] content, Guid actor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fileId = Guid.CreateVersion7(now);
        var key = $"{TenantFileKeys.Prefix(tenantContext.TenantCode)}/{fileId:N}";
        await store.PutAsync(key, await encryption.EncryptAsync(fileId, content, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var company = await IdentityDb.ScalarAsync<Guid>(c, null, "select id from org.companies order by created_at, id limit 1", cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, null, """
            insert into doc.files (id, company_id, owner_type, owner_id, file_name, content_type, size_bytes, checksum, storage_key, version_no, document_type,
                is_sensitive, status, legal_hold, legal_hold_reason, key_version, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'application/gzip', $6, $7, $8, 1, 'audit_archive', true, $9, true, 'audit archive (FR-KRN-AUD-05)', $10, $11, $12, $11, $12, 1)
            """, cancellationToken, fileId, company, OwnerType, archiveId, string.Create(CultureInfo.InvariantCulture, $"audit-{table}-{month:yyyy-MM}.jsonl.gz"),
            (long)content.Length, FileValidation.Checksum(content), key, FileStatuses.Clean, (int)TenantFileKeys.KeyVersion, now, actor).ConfigureAwait(false);
        return fileId;
    }

    // ------------------------------------------------------------------ verification

    private async Task<byte[]?> ReadFileAsync(NpgsqlConnection c, ArchiveRow row, CancellationToken cancellationToken)
    {
        var key = await IdentityDb.ScalarAsync<string?>(c, null, "select storage_key from doc.files where id = $1 and owner_type = $2 and owner_id = $3", cancellationToken,
            row.FileId, OwnerType, row.Id).ConfigureAwait(false);
        if (key is null || await store.GetAsync(key, cancellationToken).ConfigureAwait(false) is not { } stored)
        {
            return null;
        }

        try
        {
            return await encryption.DecryptAsync(row.FileId, stored, cancellationToken).ConfigureAwait(false);
        }
        catch (CryptographicException)
        {
            return [];
        }
    }

    private async Task<long> CheckChainAsync(NpgsqlConnection c, ArchiveRow row, byte[] content, List<string> problems, CancellationToken cancellationToken)
    {
        var start = new DateTimeOffset(row.Month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var expected = await ArchivedHeadBeforeAsync(c, start, cancellationToken).ConfigureAwait(false) ?? Genesis;
        var lastOfDay = new SortedDictionary<DateOnly, byte[]>();
        byte[]? firstPrev = null;
        byte[]? lastHash = null;
        long rows = 0;
        foreach (var line in Lines(content).Skip(1))
        {
            var node = JsonNode.Parse(line)!.AsObject();
            var prev = Convert.FromBase64String(node["prev"]!.GetValue<string>());
            var stored = Convert.FromBase64String(node["hash"]!.GetValue<string>());
            var values = node["v"]!.AsArray();
            var canonical = new StringBuilder();
            foreach (var value in values)
            {
                Append(canonical, value?.GetValue<string>());
            }

            if (!SHA256.HashData([.. prev, .. Encoding.UTF8.GetBytes(canonical.ToString())]).AsSpan().SequenceEqual(stored))
            {
                problems.Add(RowChanged);
            }
            else if (!prev.AsSpan().SequenceEqual(expected))
            {
                problems.Add(rows == 0 ? ChainStart : LinkBroken);
            }

            firstPrev ??= prev;
            lastHash = stored;
            expected = stored;
            var at = DateTimeOffset.Parse(values[1]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            lastOfDay[DateOnly.FromDateTime(at.UtcDateTime)] = stored;
            rows++;
        }

        if (rows != row.Rows || !Same(firstPrev, row.FirstHash) || !Same(lastHash, row.LastHash))
        {
            problems.Add(CountMismatch);
        }

        if (lastOfDay.Count > 0)
        {
            var anchors = new Dictionary<DateOnly, byte[]>();
            await using (var command = new NpgsqlCommand("select day, last_hash from aud.chain_anchors where day between $1 and $2", c))
            {
                command.Parameters.Add(new NpgsqlParameter { Value = row.Month });
                command.Parameters.Add(new NpgsqlParameter { Value = row.Month.AddMonths(1).AddDays(-1) });
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    anchors[reader.GetFieldValue<DateOnly>(0)] = (byte[])reader.GetValue(1);
                }
            }

            var copies = await AuditAnchorCopies.ReadAsync(controlPlane, tenantContext.TenantCode, row.Month, row.Month.AddMonths(1).AddDays(-1), cancellationToken).ConfigureAwait(false);
            foreach (var (day, hash) in lastOfDay)
            {
                if (!anchors.TryGetValue(day, out var anchor) || !anchor.AsSpan().SequenceEqual(hash))
                {
                    problems.Add(AnchorMismatch);
                }

                if (copies.TryGetValue(day, out var copy) && !copy.AsSpan().SequenceEqual(hash))
                {
                    problems.Add(ControlPlaneMismatch);
                }
            }
        }

        return rows;
    }

    private static long CountLines(byte[] content, ArchiveRow row, List<string> problems)
    {
        long rows = 0;
        foreach (var line in Lines(content).Skip(1))
        {
            _ = JsonNode.Parse(line);
            rows++;
        }

        if (rows != row.Rows)
        {
            problems.Add(CountMismatch);
        }

        return rows;
    }

    private static IEnumerable<string> Lines(byte[] content)
    {
        using var gzip = new GZipStream(new MemoryStream(content), CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        var header = reader.ReadLine();
        if (header is null || JsonNode.Parse(header)?["format"]?.GetValue<string>() != Format)
        {
            throw new InvalidDataException("not an audit archive");
        }

        yield return header;
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
            {
                yield return line;
            }
        }
    }

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    private static void Append(StringBuilder canonical, string? value)
    {
        if (value is null)
        {
            canonical.Append("~;");
            return;
        }

        canonical.Append(Encoding.UTF8.GetByteCount(value).ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append(';');
    }

    // ------------------------------------------------------------------ rows

    private sealed record ArchiveRow(Guid Id, string Table, DateOnly Month, long Rows, byte[]? FirstHash, byte[]? LastHash, Guid FileId, byte[] Sha256, DateTimeOffset? DroppedAt);

    private static async Task<ArchiveRow?> FindAsync(NpgsqlConnection c, string table, DateOnly month, CancellationToken cancellationToken) =>
        await ReadRowAsync(c, "table_name = $1 and month = $2", cancellationToken, table, month).ConfigureAwait(false);

    private static async Task<ArchiveRow?> RowAsync(NpgsqlConnection c, Guid id, CancellationToken cancellationToken) =>
        await ReadRowAsync(c, "id = $1", cancellationToken, id).ConfigureAwait(false);

    private static async Task<ArchiveRow?> ReadRowAsync(NpgsqlConnection c, string where, CancellationToken cancellationToken, params object[] values)
    {
        await using var command = new NpgsqlCommand($"select id, table_name, month, row_count, first_hash, last_hash, file_id, file_sha256, dropped_at from aud.archives where {where}", c);
        foreach (var v in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = v });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ArchiveRow(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2), reader.GetInt64(3), reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4),
                reader.IsDBNull(5) ? null : (byte[])reader.GetValue(5), reader.GetGuid(6), (byte[])reader.GetValue(7), reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8))
            : null;
    }

    /// <summary>The months that still have a named live partition of the table, oldest first.</summary>
    private static async Task<IReadOnlyList<DateOnly>> PartitionMonthsAsync(NpgsqlConnection c, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select ch.relname from pg_inherits i join pg_class ch on ch.oid = i.inhrelid join pg_class p on p.oid = i.inhparent join pg_namespace n on n.oid = p.relnamespace
            where n.nspname = 'aud' and p.relname = $1 and ch.relname ~ ('^' || $1 || '_p[0-9]{4}_[0-9]{2}$') order by ch.relname
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = table });
        var months = new List<DateOnly>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            months.Add(DateOnly.ParseExact(name[(table.Length + 2)..], "yyyy_MM", CultureInfo.InvariantCulture));
        }

        return months;
    }
}

