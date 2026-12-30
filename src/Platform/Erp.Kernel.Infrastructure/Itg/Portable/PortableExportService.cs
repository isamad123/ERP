using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Portable;

internal sealed record PortablePart(Guid FileId, string Name, long Size, string Sha256);

/// <summary>The request, the list and the download of portable tenant exports (S1.74b2, FR-ADM-DAT-09, R-1518).</summary>
public sealed class PortableExportService(ITenantConnectionProvider tenant, ICurrentActor actor, IClock clock, IPermissionChecker permissions, ICallerAccess access, IHeldChanges held, ExportFiles files, IJobRequests jobs, ISettings settings,
    IEnumerable<PortableExportAreas> areas, Contracts.Identity.IDeviceSessionGate? deviceGate = null)
    : IPortableExportService
{
    private const string Select = """
        select id, status, requested_by, approved_by, reason, created_at, finished_at, expires_at, manifest_sha256, error_key, parts::text,
               case when status = 'done' then manifest -> 'omittedTables' end::text, case when status = 'done' then manifest -> 'omittedColumns' end::text,
               case when status = 'done' then jsonb_path_query_array(manifest, '$.files[*].table') end::text,
               case when status = 'done' then manifest -> 'attachments' end::text
        from itg.portable_exports
        """;

    public async Task<PortableExportRequested> RequestAsync(string? reason, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500)
        {
            throw new PortableExportException("errors.portable_export.reason_required", 400);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('itg.portable_export'))", cancellationToken).ConfigureAwait(false);
        if (await PortableExportQueue.BusyAsync(c, tx, clock.UtcNow, cancellationToken).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.portable_export.already_running", 409);
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.maker_checker_requests where action_type = $1 and status = 'pending')", cancellationToken, PortableExportCodes.HeldKind).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.portable_export.waiting", 409);
        }

        var now = clock.UtcNow;
        var request = await held.SubmitAsync(new HeldChangeRequest(PortableExportCodes.HeldKind, PortableExportCodes.Table, Guid.CreateVersion7(now), new JsonObject { ["all"] = true }.ToJsonString(), reason.Trim()), tx, cancellationToken)
            .ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(now, PortableExportCodes.Requested, actor.UserId.ToString(), PortableExportCodes.Table, Severities.Warning,
            new JsonObject { ["request_id"] = request.ToString(), ["reason"] = reason.Trim() }, actor.UserId), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PortableExportRequested(request);
    }

    public Task RequireReaderAsync(CancellationToken cancellationToken) => RequireAsync(cancellationToken);

    public async Task RequireRequestAsync(Guid requestId, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        if (!await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.maker_checker_requests where id = $1 and action_type = $2)", cancellationToken, requestId, PortableExportCodes.HeldKind).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.portable_export.not_found", 404);
        }
    }

    public async Task<IReadOnlyList<PortableExportView>> ListAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await Access.ApiClientService.ReadAsync(c, null, Select + " order by created_at desc, id desc limit 100", Map, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PortableExportView> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return (await Access.ApiClientService.ReadAsync(c, null, Select + " where id = $1", Map, cancellationToken, id).ConfigureAwait(false)).SingleOrDefault()
               ?? throw new PortableExportException("errors.portable_export.not_found", 404);
    }

    public async Task<PortableExportView> StartAsync(Guid id, CancellationToken cancellationToken)
    {
        var view = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (view.RequestedBy != actor.UserId)
        {
            throw new PortableExportException("errors.portable_export.not_yours", 403);
        }

        // An approval is used within the days an export is kept.
        var keep = (await settings.GetAsync(KernelSettingKeys.ItgExportKeepDays, (Guid?)null, cancellationToken).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.Number } k && k.TryGetInt32(out var kd) ? kd : 7;
        if (view.Status == "approved" && view.CreatedAt.AddDays(keep) <= clock.UtcNow)
        {
            throw new PortableExportException("errors.portable_export.expired", 410);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('itg.portable_export'))", cancellationToken).ConfigureAwait(false);
        if (await PortableExportQueue.BusyAsync(c, tx, clock.UtcNow, cancellationToken).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.portable_export.already_running", 409);
        }

        var moved = await IdentityDb.ExecuteAsync(c, tx, "update itg.portable_exports set status = 'queued', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'approved'",
            cancellationToken, id, clock.UtcNow, actor.UserId).ConfigureAwait(false);
        if (moved == 0)
        {
            throw new PortableExportException("errors.portable_export.not_ready", 409);
        }

        await jobs.QueueAsync(new JobRequest(PortableExportCodes.Job, null, JsonSerializer.SerializeToElement(new { export_id = id.ToString("D") }), actor.UserId), tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PortableExportFile> DownloadAsync(Guid id, int part, CancellationToken cancellationToken)
    {
        var view = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (view.RequestedBy != actor.UserId)
        {
            throw new PortableExportException("errors.portable_export.not_yours", 403);
        }

        if (view.Status == "expired" || (view.ExpiresAt is { } until && until <= clock.UtcNow))
        {
            throw new PortableExportException("errors.portable_export.expired", 410);
        }

        if (view.Status != "done" || part < 1 || part > view.Parts.Count)
        {
            throw new PortableExportException("errors.portable_export.not_ready", 409);
        }

        // Any part of a copy of all data may hold pay, so a phone is asked for every one (R-2626).
        if (await PhoneGate.RefusalAsync(deviceGate, Contracts.Identity.MobileCodes.PayFunction, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            throw new PortableExportException(refused, 403);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var parts = JsonSerializer.Deserialize<List<PortablePart>>((await IdentityDb.ScalarAsync<string>(c, null, "select parts::text from itg.portable_exports where id = $1", cancellationToken, id).ConfigureAwait(false))!)!;
        var content = await files.ReadAsync(parts[part - 1].FileId, id, cancellationToken, PortableExportCodes.OwnerType).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await AuditDb.AppendSecurityEventAsync(c, tx, new SecurityEventRecord(clock.UtcNow, PortableExportCodes.Downloaded, actor.UserId.ToString(), PortableExportCodes.Table, Severities.Warning,
            new JsonObject { ["export_id"] = id.ToString(), ["part"] = part }, actor.UserId), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PortableExportFile(content, parts[part - 1].Name);
    }

    private PortableExportView Map(NpgsqlDataReader r)
    {
        var parts = r.IsDBNull(10) ? [] : JsonSerializer.Deserialize<List<PortablePart>>(r.GetString(10))!;
        return new PortableExportView(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.GetGuid(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5),
            r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateTimeOffset>(7), r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
            [.. parts.Select((p, i) => new PortableExportPartView(i + 1, p.Name, p.Size, p.Sha256))])
        {
            LeftOut = r.IsDBNull(11) ? [] : LeftOut(r.GetString(11), r.IsDBNull(12) ? "[]" : r.GetString(12), r.IsDBNull(13) ? "[]" : r.GetString(13)),
            Files = r.IsDBNull(14) ? null : FilesOf(r.GetString(14)),
        };

        static PortableExportFiles FilesOf(string json)
        {
            var o = JsonNode.Parse(json)!;
            return new PortableExportFiles((int)o["files"]!, (long)o["bytes"]!, o["lost"]!.AsArray().Count,
                [.. o["omitted"]!.AsArray().Select(k => new PortableExportFilesLeftOut((string)k!["ownerType"]!, (string)k["reason"]!, k["files"] is null))]);
        }
    }

    /// <summary>The manifest's lists of what is missing, counted by area and reason. A table that is in the copy without some of its rows counts too: something of it is missing.</summary>
    private List<PortableExportLeftOut> LeftOut(string omittedTables, string omittedColumns, string writtenTables)
    {
        string AreaOf(string table) => areas.Select(a => a.Tables.GetValueOrDefault(table)).FirstOrDefault(a => a is not null) ?? table[..table.IndexOf('.', StringComparison.Ordinal)];
        static IEnumerable<JsonObject> Rows(string json) => (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>();
        var held = (JsonNode.Parse(writtenTables) as JsonArray ?? []).Select(t => AreaOf((string)t!)).ToHashSet(StringComparer.Ordinal);
        var tables = Rows(omittedTables).Select(t => (Area: AreaOf((string)t["table"]!), Reason: (string)t["reason"]!)).ToLookup(t => t);
        var columns = Rows(omittedColumns).Select(c => (Column: (string)c["column"]!, Reason: (string)c["reason"]!)).Select(c => (Area: AreaOf(c.Column[..c.Column.LastIndexOf('.')]), c.Reason)).ToLookup(c => c);
        return [.. tables.Select(t => t.Key).Union(columns.Select(c => c.Key)).OrderBy(k => k.Area, StringComparer.Ordinal).ThenBy(k => k.Reason, StringComparer.Ordinal)
            .Select(k => new PortableExportLeftOut(k.Area, k.Reason, tables[k].Count(), columns[k].Count(), !held.Contains(k.Area)))];
    }

    private async Task RequireAsync(CancellationToken ct)
    {
        // The export is customer-wide, so only an assignment for all companies may ask for, see or download it.
        if (!await permissions.HasPermissionAsync(PortableExportPermissions.Manage, ct).ConfigureAwait(false)
            || !await access.CoversCompanyAsync(PortableExportPermissions.Manage, null, ct).ConfigureAwait(false))
        {
            throw new PortableExportException("errors.access.forbidden", 403);
        }
    }
}

internal static class PortableExportQueue
{
    /// <summary>One export at a time; a row untouched for longer than the run may take belongs to a stopped worker and no longer blocks.</summary>
    public static Task<bool> BusyAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, CancellationToken ct) =>
        IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from itg.portable_exports where status in ('queued', 'running') and updated_at > $1)", ct, now.AddHours(-5))!;
}

/// <summary>The second person's approval: makes the export row; the requester then starts it, so the job runs as them (R-1604) (FR-XM-32: the kernel refuses the requester).</summary>
public sealed class PortableExportHandler(IServiceProvider services) : IHeldChangeHandler, Access.ICustomerWideHeldChange
{
    public string Kind => PortableExportCodes.HeldKind;

    public string ApprovePermission => PortableExportPermissions.Manage;

    // It belongs to the whole customer: somebody else must be able to decide it for all companies (R-2980).
    Task<IReadOnlyList<string>?> Access.ICustomerWideHeldChange.NeededForAllCompaniesAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>?>([ApprovePermission]);

    // The copy holds every company, so only an approver for all companies sees or decides it (review M1).
    public Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        services.GetRequiredService<ICallerAccess>().CoversCompanyAsync(PortableExportPermissions.Manage, null, cancellationToken).AsTask();

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var tx = (NpgsqlTransaction)transaction;
        return await PortableExportQueue.BusyAsync(tx.Connection!, tx, services.GetRequiredService<IClock>().UtcNow, cancellationToken).ConfigureAwait(false) ? new HeldChangeProblem("errors.portable_export.already_running") : null;
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!await VisibleAsync(change, transaction, cancellationToken).ConfigureAwait(false))
        {
            return new HeldChangeProblem("errors.access.forbidden");
        }

        if (await CheckAsync(change, transaction, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        var tx = (NpgsqlTransaction)transaction;
        var c = tx.Connection!;
        var by = services.GetRequiredService<ICurrentActor>().UserId;
        var audit = services.GetRequiredService<IAuditContext>();
        var now = services.GetRequiredService<IClock>().UtcNow;
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into itg.portable_exports (id, requested_by, approved_by, request_id, reason, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'approved', $6, $3, $6, $3, 1)
            """, cancellationToken, id, change.RequestedBy, by, change.RequestId, change.Reason!, now).ConfigureAwait(false);
        await AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, by, audit.ActorKind, PortableExportCodes.Table, id, null, "create",
            new JsonArray(new JsonObject { ["field"] = "status", ["before"] = null, ["after"] = "approved" }), null, audit.CorrelationId, audit.IpAddress, audit.Source, by)], cancellationToken).ConfigureAwait(false);
        return null;
    }

    public Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        Task.FromResult(new HeldChangeDescription(new Dictionary<string, string> { ["en"] = "Copy of all company data", ["ur"] = "کمپنی کے تمام ڈیٹا کی نقل" },
            [new HeldChangeDetail("portable.held.contents", "key", Text: "portable.held.all_data")]));
}
