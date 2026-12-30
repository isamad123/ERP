using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Portable;

/// <summary>Sizes of the parts; a test shrinks them.</summary>
public sealed record PortableExportOptions(long PartBytes = 64 * 1024 * 1024, int RowsPerFile = 50_000, long FileBytes = 16 * 1024 * 1024)
{
    public static PortableExportOptions Default { get; } = new();
}

/// <summary>
/// The job <see cref="PortableExportCodes.Job"/> (S1.74b2, FR-ADM-DAT-09, R-1518): reads the customer's business tables in one repeatable-read transaction, writes CSV (configuration as
/// JSON) into zip parts, opens the field-encrypted columns with the customer's key, records every left-out table and column with its reason, and writes a manifest of row counts
/// and SHA-256 per file (in the last part). It runs as the requester and reads no sensitive value they may not read themselves (R-1604), records what it showed in the access log, and marks every part with who it was made for (R-1605).
/// The attached files follow the rows (slice G19, R-3370, <see cref="PortableExportAttachments"/>).
/// Values are written as stored text, without the spreadsheet formula protection of the export centre: these files are for migration, not Excel.
/// </summary>
public sealed class PortableExportJob : IJobHandler
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public string Code => PortableExportCodes.Job;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var id = job.Parameters.ValueKind == JsonValueKind.Object && job.Parameters.TryGetProperty("export_id", out var p) && p.TryGetGuid(out var g) ? g : throw new InvalidOperationException("The run needs export_id.");
        var sp = job.Services;
        var clock = sp.GetRequiredService<IClock>();
        var tenant = sp.GetRequiredService<ITenantConnectionProvider>();
        var files = sp.GetRequiredService<ExportFiles>();
        var options = sp.GetService<PortableExportOptions>() ?? PortableExportOptions.Default;
        var system = BaselineSeed.SystemUserId;

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var claimed = await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'running', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status in ('queued', 'running') and requested_by = $4",
            cancellationToken, id, clock.UtcNow, system, sp.GetRequiredService<ICurrentActor>().UserId).ConfigureAwait(false);
        if (claimed == 0)
        {
            await job.LogAsync("warning", "The export is not waiting; nothing done.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var parts = new List<PortablePart>();
        try
        {
            // A run taken again starts clean: the parts of the stopped attempt are destroyed.
            await PortableExportExpiry.PurgeFilesAsync(c, files, id, system, cancellationToken).ConfigureAwait(false);

            // Made with the requester's rights: they must still hold the permission for all companies when the run starts.
            if (!await sp.GetRequiredService<IPermissionChecker>().HasPermissionAsync(PortableExportPermissions.Manage, cancellationToken).ConfigureAwait(false)
                || !await sp.GetRequiredService<ICallerAccess>().CoversCompanyAsync(PortableExportPermissions.Manage, null, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("The requester no longer holds the export permission for all companies.");
            }

            var manifestHash = await BuildAsync(sp, id, parts, options, files, cancellationToken).ConfigureAwait(false);
            var keep = (await sp.GetRequiredService<ISettings>().GetAsync(KernelSettingKeys.ItgExportKeepDays, (Guid?)null, cancellationToken).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.Number } k && k.TryGetInt32(out var kd) ? kd : 7;
            var now = clock.UtcNow;
            await IdentityDb.ExecuteAsync(c, null, """
                update itg.portable_exports set status = 'done', manifest = $2, manifest_sha256 = $3, parts = $4, finished_at = $5, expires_at = $6, error_key = null, updated_at = $5, updated_by = $7, row_version = row_version + 1
                where id = $1
                """, cancellationToken, id, new JsonPayload(manifestHash.Manifest), manifestHash.Hash,
                new JsonPayload(JsonSerializer.Serialize(parts)), now, now.AddDays(keep), system).ConfigureAwait(false);
            await job.LogAsync("info", $"Portable export written in {parts.Count} part(s).", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A time limit or a stopping worker is a failure too: nothing of the run may stay behind.
            await PortableExportExpiry.PurgeFilesAsync(c, files, id, system, CancellationToken.None).ConfigureAwait(false);

            await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'failed', error_key = 'errors.portable_export.failed', parts = null, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
                CancellationToken.None, id, clock.UtcNow, system).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<(string Manifest, string Hash)> BuildAsync(IServiceProvider sp, Guid id, List<PortablePart> parts, PortableExportOptions options, ExportFiles files, CancellationToken ct)
    {
        var tenant = sp.GetRequiredService<ITenantConnectionProvider>();
        var clock = sp.GetRequiredService<IClock>();
        var code = sp.GetRequiredService<ITenantContext>().TenantCode;
        var encryptor = await TenantFieldKeys.LoadAsync(sp.GetRequiredService<ISecretStore>(), code, ct).ConfigureAwait(false);
        var company = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        await using var c = company;
        var companyId = await IdentityDb.ScalarAsync<Guid>(c, null, "select id from org.companies order by created_at, id limit 1", ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);

        var tables = await ReadTablesAsync(c, tx, ct).ConfigureAwait(false);
        var omittedTables = new JsonArray();
        var omittedColumns = new JsonArray();
        var catalog = sp.GetRequiredService<ResourceCatalog>();
        var fields = sp.GetRequiredService<IFieldAccess>();
        var requester = sp.GetRequiredService<ICurrentActor>().UserId;
        var requesterName = await IdentityDb.ScalarAsync<string>(c, tx, "select username from iam.users where id = $1", ct, requester).ConfigureAwait(false);
        var takenAt = clock.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var watermark = $"Portable export {id} of {code}. Made for {requesterName} ({requester}) on {takenAt}. Confidential: contains personal data.";
        var shown = new List<(string Table, List<string> Fields, int Rows)>();
        var masked = sp.GetServices<PortableExportMasking>().SelectMany(m => m.Columns).ToHashSet(StringComparer.Ordinal);
        static string ResourceOf(string permission) => permission[..permission.LastIndexOf('.')];
        // Held by a role whose assignment is for all companies and whose data scope covers every record (review R3).
        async Task<bool> HoldsAsync(string permission, string scopeResource) =>
            await fields.ForEveryRowGrantedAsync(new FieldCatalog(scopeResource, []), catalog.Find(scopeResource)?.IsScoped ?? true, permission, scopeResource, ct).ConfigureAwait(false) is not null;
        async Task<bool> ReadsSalaryAsync(string table) =>
            catalog.Find(table) is { } r
            && await fields.ForEveryRowGrantedAsync(r.Fields, r.IsScoped, table + ".read", table, ct).ConfigureAwait(false) is { } map
            && r.Fields.Fields.Where(f => f.FieldClass == "salary").All(f => map.Of(f.Key) >= FieldAccessLevel.ReadOnly);

        // A column a service shows only with a further permission (second re-review N1). Offer terms also name the candidate, so the whole name must be readable.
        async Task<bool> FurtherMissingAsync(string column)
        {
            if (PortableExportRules.FurtherPermissions(column) is not { } needed)
            {
                return false;
            }

            var held = false;
            foreach (var permission in needed)
            {
                held = held || await HoldsAsync(permission, ResourceOf(permission)).ConfigureAwait(false);
            }

            if (held && column == "hrm.offers.terms_text")
            {
                var candidates = catalog.Find("hrm.candidates");
                var levels = candidates is null ? null : await fields.ForEveryRowGrantedAsync(candidates.Fields, candidates.IsScoped, "hrm.candidates.read", "hrm.candidates", ct).ConfigureAwait(false);
                held = levels is not null && candidates!.Fields.Fields.Where(f => f.IsName).All(f => levels.Of(f.Key) >= FieldAccessLevel.ReadOnly);
            }

            return !held;
        }

        // Rows the services show only to holders of a further right (review R1): salary letters, and papers of a restricted type.
        async Task<(string Keep, string Reason)?> HiddenRowsAsync(string table)
        {
            if (table == "hrm.employee_letters")
            {
                // As the letters themselves (G9, R-3302, R-3524, R-3526): a role that makes or issues letters, the right to see salaries and the field rules that show them, a role that makes HR's letters, and of the requester's own the ones they have been given.
                var hrs = new FieldCatalog(table, [new FieldInfo("hr_letters", "HrLetters", null)]);
                var maker = await HoldsAsync(table + ".create", table).ConfigureAwait(false) || await HoldsAsync(table + ".issue", table).ConfigureAwait(false);
                var salaries = maker && await HoldsAsync("hrm.pay.compensation.read", "hrm.compensation_assignments").ConfigureAwait(false)
                    && await ReadsSalaryAsync("hrm.compensation_assignments").ConfigureAwait(false) && await ReadsSalaryAsync("hrm.compensation_lines").ConfigureAwait(false);
                async Task<bool> MakesHrsAsync(string action) => (await fields.ForEveryRowGrantedAsync(hrs, true, table + action, table, ct).ConfigureAwait(false))?.Shows("hr_letters") == true;
                var others = await MakesHrsAsync(".create").ConfigureAwait(false) || await MakesHrsAsync(".issue").ConfigureAwait(false);
                var kinds = (salaries, others) switch { (true, true) => string.Empty, (true, false) => "contains_salary and ", (false, true) => "not contains_salary and ", _ => "false and " };
                return ($"""
                    {kinds}(status in ('issued', 'acknowledged') or employment_id not in (select e.id from hrm.employments e
                      where e.person_id in (select m.person_id from hrm.employments m where m.user_ref = '{requester:D}')))
                    """, PortableExportRules.NotReadable);
            }

            if (table == "hrm.loan_adjustments")
            {
                // As in the list of the application (design key not_own, R-3161): not the rows about the requester's own loans.
                return ($"""
                    loan_id not in (select l.id from hrm.loans l join hrm.employments e on e.id = l.employment_id
                      where e.person_id in (select m.person_id from hrm.employments m where m.user_ref = '{requester:D}'))
                    """, PortableExportRules.NotReadable);
            }

            if (table == "hrm.employee_documents")
            {
                var papers = new FieldCatalog("hrm.employee_documents",
                    [new FieldInfo("personal_paper", "PersonalPaper", "personal"), new FieldInfo("restricted_paper", "RestrictedPaper", "restricted")]);
                var levels = await fields.ForEveryRowGrantedAsync(papers, true, "hrm.employee_documents.read", "hrm.employee_documents", ct).ConfigureAwait(false);
                if (levels is null || levels.Of("personal_paper") < FieldAccessLevel.ReadOnly)
                {
                    return ("false", PortableExportRules.NotReadable);
                }

                return levels.Of("restricted_paper") >= FieldAccessLevel.ReadOnly ? null : ("""
                    document_type not in (select i.code from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id
                      where l.code = 'hrm.document_types' and coalesce(i.attributes ->> 'fieldClass', 'personal') <> 'personal')
                    """, PortableExportRules.NotReadable);
            }

            return null;
        }
        var listed = new JsonArray();
        using var zip = new PartWriter(options, watermark, async (bytes, number) =>
        {
            var name = $"portable-{code}-{number:D3}.zip";
            var fileId = await files.StoreAsync(bytes, name, "application/zip", companyId, id, null, ct, PortableExportCodes.OwnerType, "portable_export").ConfigureAwait(false);
            parts.Add(new PortablePart(fileId, name, bytes.LongLength, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        });

        var known = new HashSet<string>(StringComparer.Ordinal);
        await using (var codes = new NpgsqlCommand("select code from iam.permissions", c, tx))
        await using (var reader = await codes.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                known.Add(reader.GetString(0));
            }
        }

        foreach (var (table, columns, key) in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (PortableExportRules.TableOmitted(table) is { } why)
            {
                omittedTables.Add(new JsonObject { ["table"] = table, ["reason"] = why });
                continue;
            }

            // What the requester may read of this table. Fail closed: a table they hold no covering read right for is left out whole (R-1604).
            var resource = catalog.Find(table);
            var governing = PortableExportRules.Governing(table);
            var payTable = PortableExportRules.PayTable(table);
            FieldAccessMap? access = null;
            var mayRead = false;
            if (payTable is { } pay)
            {
                mayRead = await HoldsAsync(pay.Permission, pay.SalaryOf).ConfigureAwait(false) && await ReadsSalaryAsync(pay.SalaryOf).ConfigureAwait(false);
            }
            else if (resource is not null)
            {
                // The right to read may be another resource's permission; the field rules are always this table's own (review R2).
                var permission = governing ?? table + ".read";
                var scoped = ResourceOf(permission);
                access = await fields.ForEveryRowGrantedAsync(resource.Fields, catalog.Find(scoped)?.IsScoped ?? true, permission, scoped, ct).ConfigureAwait(false);
                mayRead = access is not null && (access.Levels.Count == 0 || access.Levels.Values.Any(l => l > FieldAccessLevel.Hidden));
            }
            else
            {
                mayRead = PortableExportRules.IsOpen(table) || (governing is not null && await HoldsAsync(governing, ResourceOf(governing)).ConfigureAwait(false));
            }

            if (mayRead && PortableExportRules.SalaryAlsoOf(table) is { } salaryOf)
            {
                mayRead = await ReadsSalaryAsync(salaryOf).ConfigureAwait(false);
            }

            if (!mayRead)
            {
                // A table no role can open says so, else even the fullest copy would look as if its requester lacked a right (review S1.74d3 L9).
                var opens = payTable?.Permission ?? governing ?? (resource is null ? null : table + ".read");
                omittedTables.Add(new JsonObject { ["table"] = table, ["reason"] = opens is not null && known.Contains(opens) ? PortableExportRules.NotReadable : PortableExportRules.NoPermission });
                continue;
            }

            var classed = new List<string>();
            var kept = new List<(string Name, bool Encrypted)>();
            foreach (var (name, type) in columns)
            {
                var column = $"{table}.{name}";
                var omitted = PortableExportRules.ColumnOmitted(table, name);
                var info = resource?.Fields.Find(name);
                var reveal = PortableExportRules.RevealPermission(column);
                var sensitive = info?.FieldClass is not null || info?.IsName == true || type == "bytea" || masked.Contains(column);
                if (omitted is null && await FurtherMissingAsync(column).ConfigureAwait(false))
                {
                    omitted = PortableExportRules.NotReadable;
                }

                if (omitted is null)
                {
                    if (payTable is not null)
                    {
                        classed.Add(name);
                    }
                    else if (reveal is not null)
                    {
                        if (await HoldsAsync(reveal, ResourceOf(reveal)).ConfigureAwait(false) && (info is null || access!.Of(info.Key) >= FieldAccessLevel.ReadOnly))
                        {
                            classed.Add(name);
                        }
                        else
                        {
                            omitted = PortableExportRules.NotReadable;
                        }
                    }
                    else if (info is null)
                    {
                        // A column the field catalogue does not describe: a sealed one has no reviewed reveal right.
                        if (type == "bytea")
                        {
                            omitted = PortableExportRules.Sealed;
                        }
                        else if (sensitive)
                        {
                            classed.Add(name);
                        }
                    }
                    else if (access!.Of(info.Key) < FieldAccessLevel.ReadOnly
                        || (info.IsCustom && access.Levels.Where(l => l.Key.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal)).Any(l => l.Value < FieldAccessLevel.ReadOnly)))
                    {
                        omitted = PortableExportRules.NotReadable;
                    }
                    else if (sensitive)
                    {
                        classed.Add(info.Key);
                    }
                }

                if (omitted is null)
                {
                    kept.Add((name, type == "bytea"));
                }
                else
                {
                    omittedColumns.Add(new JsonObject { ["column"] = column, ["reason"] = omitted });
                }
            }

            if (kept.Count == 0)
            {
                omittedTables.Add(new JsonObject { ["table"] = table, ["reason"] = PortableExportRules.NotReadable });
                continue;
            }

            var filter = PortableExportRules.RowFilter(table) ?? await HiddenRowsAsync(table).ConfigureAwait(false);
            if (filter is { } f)
            {
                omittedTables.Add(new JsonObject { ["table"] = table, ["reason"] = f.Reason, ["rows"] = "some" });
            }

            var sql = $"select {string.Join(", ", kept.Select(k => k.Encrypted ? Quote(k.Name) : Quote(k.Name) + "::text"))} from {table}{(filter is { } r ? " where " + r.Keep : string.Empty)}{(key.Count > 0 ? " order by " + string.Join(", ", key.Select(Quote)) : string.Empty)}";
            await using var command = new NpgsqlCommand(sql, c, tx);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var json = PortableExportRules.IsConfiguration(table);
            var total = 0;
            var chunk = new List<string?[]>();
            var size = 0L;
            var number = 0;
            async Task FlushAsync()
            {
                number++;
                var name = json ? $"configuration/{table}.{number:D4}.json" : $"data/{table}.{number:D4}.csv";
                var bytes = json ? Json(kept.Select(k => k.Name).ToList(), chunk) : Csv(kept.Select(k => k.Name).ToList(), chunk);
                var part = await zip.AddAsync(name, bytes).ConfigureAwait(false);
                listed.Add(new JsonObject { ["name"] = name, ["table"] = table, ["rows"] = chunk.Count, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)), ["part"] = part });
                total += chunk.Count;
                chunk.Clear();
                size = 0;
            }

            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new string?[kept.Count];
                for (var i = 0; i < kept.Count; i++)
                {
                    if (await reader.IsDBNullAsync(i, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    row[i] = kept[i].Encrypted ? Open(encryptor, reader.GetFieldValue<byte[]>(i), PortableExportRules.Purpose(table, kept[i].Name)) : reader.GetString(i);
                }

                chunk.Add(row);
                size += row.Sum(v => (long)(v?.Length ?? 0));
                if (chunk.Count >= options.RowsPerFile || size >= options.FileBytes)
                {
                    await FlushAsync().ConfigureAwait(false);
                }
            }

            if (chunk.Count > 0 || number == 0)
            {
                await FlushAsync().ConfigureAwait(false);
            }

            if (classed.Count > 0 && total > 0)
            {
                shown.Add((table, classed, total));
            }
        }

        // The files are listed in the snapshot of the rows; their contents are read after it, so that hours of copying hold no transaction open.
        var attached = await PortableExportAttachments.ReadAsync(c, tx, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        var attachments = new PortableExportAttachments([.. sp.GetServices<IAttachmentOwner>()], sp.GetRequiredService<IFileStore>(), sp.GetRequiredService<FileEncryption>());
        var indexNo = 0;
        await attachments.WriteAsync(attached, (name, bytes) => zip.AddAsync(name, bytes, CompressionLevel.Fastest), async rows =>
        {
            var name = $"files/index.{++indexNo:D4}.csv";
            var bytes = Csv([.. PortableExportAttachments.IndexColumns], rows);
            var part = await zip.AddAsync(name, bytes).ConfigureAwait(false);
            listed.Add(new JsonObject { ["name"] = name, ["table"] = "doc.files", ["rows"] = rows.Count, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)), ["part"] = part });
        }, c, ct).ConfigureAwait(false);

        var manifest = new JsonObject
        {
            ["format"] = "erp.portable-export/2",
            ["tenant"] = code,
            ["takenAt"] = takenAt,
            ["requestedBy"] = requester.ToString("D"),
            ["watermark"] = watermark,
            ["files"] = listed,
            ["omittedTables"] = omittedTables,
            ["omittedColumns"] = omittedColumns,
            ["omittedSchemas"] = new JsonArray(new JsonObject { ["schema"] = "aud", ["reason"] = "audit" }, new JsonObject { ["schema"] = "job", ["reason"] = "machinery" }, new JsonObject { ["schema"] = "meta", ["reason"] = "machinery" }),
            ["attachments"] = new JsonObject { ["files"] = attachments.Written.Files, ["bytes"] = attachments.Written.Bytes, ["omitted"] = attachments.Omitted, ["lost"] = attachments.Lost },
            ["note"] = "Values are raw text for migration (not spreadsheet-safe). The attached files are under files/ and named with their record and checksum in files/index; the change log is not included. A table, column or kind of file marked not_readable_by_requester needs a requester who holds its read or reveal permission for all companies.",
        }.ToJsonString();
        var manifestBytes = Utf8.GetBytes(manifest);
        await zip.AddAsync("manifest.json", manifestBytes).ConfigureAwait(false);
        await zip.CloseAsync().ConfigureAwait(false);

        // The access log is written before anyone can download (the export is not marked done until this returns).
        var accessLog = sp.GetRequiredService<ISensitiveAccessLog>();
        foreach (var (table, names, rows) in shown)
        {
            await accessLog.RecordAsync(table, null, names, "export", rows, ct).ConfigureAwait(false);
        }

        foreach (var (ownerType, count) in attachments.Sensitive)
        {
            await accessLog.RecordAsync("doc.files", null, ["content"], "export", count, null, ownerType, ct).ConfigureAwait(false);
        }

        await using var audit = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        await using var auditTx = await audit.BeginTransactionAsync(ct).ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(audit, auditTx, new SecurityEventRecord(clock.UtcNow, PortableExportCodes.Completed, requester.ToString(), PortableExportCodes.Table, Severities.Warning,
            new JsonObject
            {
                ["export_id"] = id.ToString(),
                ["tables"] = new JsonArray([.. shown.Select(s => (JsonNode?)new JsonObject { ["table"] = s.Table, ["fields"] = new JsonArray([.. s.Fields.Select(f => (JsonNode?)JsonValue.Create(f))]), ["rows"] = s.Rows })]),
                ["attached_files"] = attachments.Written.Files,
                ["sensitive_files"] = attachments.Sensitive.Values.Sum(),
            }, requester), ct).ConfigureAwait(false);
        await auditTx.CommitAsync(ct).ConfigureAwait(false);
        return (manifest, Convert.ToHexStringLower(SHA256.HashData(manifestBytes)));
    }

    private static string Open(VersionedFieldEncryptor encryptor, byte[] value, string purpose)
    {
        var plain = encryptor.Decrypt(value, purpose);
        try
        {
            return Utf8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static async Task<List<(string Table, List<(string Name, string Type)> Columns, List<string> Key)>> ReadTablesAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct)
    {
        var tables = new List<(string, List<(string, string)>, List<string>)>();
        await using (var command = new NpgsqlCommand("""
            select n.nspname || '.' || t.relname, a.attname, format_type(a.atttypid, null)
            from pg_class t join pg_namespace n on n.oid = t.relnamespace join pg_attribute a on a.attrelid = t.oid and a.attnum > 0 and not a.attisdropped
            where t.relkind in ('r', 'p') and not t.relispartition and n.nspname = any($1)
            order by 1, a.attnum
            """, c, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = PortableExportRules.Schemas.ToArray() });
            await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                if (tables.Count == 0 || tables[^1].Item1 != r.GetString(0))
                {
                    tables.Add((r.GetString(0), [], []));
                }

                tables[^1].Item2.Add((r.GetString(1), r.GetString(2)));
            }
        }

        await using (var command = new NpgsqlCommand("""
            select n.nspname || '.' || t.relname, a.attname
            from pg_index i join pg_class t on t.oid = i.indrelid join pg_namespace n on n.oid = t.relnamespace
            cross join lateral unnest(i.indkey) with ordinality k(attnum, ord) join pg_attribute a on a.attrelid = t.oid and a.attnum = k.attnum
            where i.indisprimary and n.nspname = any($1) order by 1, k.ord
            """, c, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = PortableExportRules.Schemas.ToArray() });
            await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var keys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                (keys.TryGetValue(r.GetString(0), out var list) ? list : keys[r.GetString(0)] = []).Add(r.GetString(1));
            }

            return [.. tables.Select(t => (t.Item1, t.Item2, keys.GetValueOrDefault(t.Item1) ?? []))];
        }
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static byte[] Csv(List<string> names, List<string?[]> rows)
    {
        var text = new StringBuilder();
        text.AppendJoin(',', names.Select(Cell)).Append("\r\n");
        foreach (var row in rows)
        {
            // A null is an empty unquoted cell; an empty text is a quoted empty cell.
            text.AppendJoin(',', row.Select(v => v is null ? string.Empty : Cell(v))).Append("\r\n");
        }

        return Utf8.GetBytes(text.ToString());
    }

    private static string Cell(string value) => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static byte[] Json(List<string> names, List<string?[]> rows) =>
        Utf8.GetBytes(new JsonArray([.. rows.Select(row => (JsonNode?)new JsonObject(names.Select((n, i) => new KeyValuePair<string, JsonNode?>(n, row[i] is { } v ? JsonValue.Create(v) : null))))]).ToJsonString());

    private sealed class PartWriter(PortableExportOptions options, string watermark, Func<byte[], int, Task> store) : IDisposable
    {
        private MemoryStream _stream = new();
        private ZipArchive? _zip;
        private int _number;

        /// <summary>Adds one file and answers the part number it went into.</summary>
        public async Task<int> AddAsync(string name, byte[] content, CompressionLevel level = CompressionLevel.Optimal)
        {
            if (_zip is null)
            {
                _zip = new ZipArchive(_stream, ZipArchiveMode.Create, leaveOpen: true);
                await using var mark = _zip.CreateEntry("WATERMARK.txt").Open();
                await mark.WriteAsync(Utf8.GetBytes(watermark)).ConfigureAwait(false);
            }

            var entry = _zip.CreateEntry(name, level);
            await using (var s = entry.Open())
            {
                await s.WriteAsync(content).ConfigureAwait(false);
            }

            var part = _number + 1;
            if (_stream.Length >= options.PartBytes)
            {
                await CloseAsync().ConfigureAwait(false);
            }

            return part;
        }

        public void Dispose()
        {
            _zip?.Dispose();
            _stream.Dispose();
        }

        public async Task CloseAsync()
        {
            if (_zip is null)
            {
                return;
            }

            _zip.Dispose();
            _zip = null;
            await store(_stream.ToArray(), ++_number).ConfigureAwait(false);
            _stream = new MemoryStream();
        }
    }
}
