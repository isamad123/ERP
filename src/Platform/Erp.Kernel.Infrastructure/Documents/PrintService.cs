using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Documents;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Itg;
using Erp.Kernel.Infrastructure.Org;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Printers and the print queue (FR-KRN-DOC-09 to -11, R-1713, R-1719). A job is made by a person, from a document they may produce; its content is copied
/// to an encrypted spool file that only the agent of the printer can read, and the copy is destroyed when the job ends. The agent is an API client: it
/// sees only the jobs of its own printers. A failed job is tried three times; a job taken and not reported for ten minutes is offered again.
/// </summary>
public sealed partial class PrintService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller, ApiClientContext client,
    ITemplateService templates, IAttachmentService attachments, ExportFiles spool, IEnumerable<ITemplateDataProvider> providers, IAuditContext audit) : IPrintService
{
    public const string PrintersTable = "doc.printers";
    public const string JobsTable = "doc.print_jobs";
    public const string OwnerType = "doc.print_jobs";
    public const string NotFound = "errors.data.not_found";
    public const string Invalid = "errors.doc.print_invalid";
    public const string Duplicate = "errors.doc.printer_duplicate";
    public const string NoPrinter = "errors.doc.no_printer";
    public const string NotPrintable = "errors.doc.not_printable";
    public const string Gone = "errors.doc.print_content_gone";
    public const string Stale = "errors.data.concurrency";
    public const int MaxAttempts = 3;
    public const int MaxBatch = 100;
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    private static readonly string[] Kinds = ["document", "label", "cheque"];

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,39}$")]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")]
    private static partial Regex ErrorPattern();

    // ------------------------------------------------------------------ printers

    public async Task<IReadOnlyList<PrinterView>> PrintersAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(PrintPermissions.PrintersRead, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await PrintersAsync(c, null, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PrinterView> AddPrinterAsync(PrinterWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        await RequireAllAsync(PrintPermissions.PrintersManage, cancellationToken).ConfigureAwait(false);
        var code = write.Code?.Trim() ?? string.Empty;
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await CheckAsync(c, tx, code, write, cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into doc.printers (id, code, name, kind, location_id, routes, api_client_id, is_active, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6::jsonb, $7, $8, $9, $10, $9, $10)
                """, cancellationToken, id, code, write.Name.Trim(), write.Kind, write.LocationId, JsonSerializer.Serialize(write.Routes ?? []), write.ApiClientId, write.IsActive, now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new DocumentException(Duplicate, 409);
        }

        await LogAsync(c, tx, PrintersTable, id, null, "create", now, [("code", null, code, false), ("kind", null, write.Kind, false), ("api_client_id", null, write.ApiClientId, false), ("routes", null, JsonSerializer.Serialize(write.Routes ?? []), false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (await PrintersAsync(c, null, id, cancellationToken).ConfigureAwait(false))[0];
    }

    public async Task<PrinterView> ChangePrinterAsync(Guid id, PrinterWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        await RequireAllAsync(PrintPermissions.PrintersManage, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var before = (await PrintersAsync(c, tx, id, cancellationToken).ConfigureAwait(false)).FirstOrDefault() ?? throw new DocumentException(NotFound, 404);
        await CheckAsync(c, tx, before.Code, write, cancellationToken).ConfigureAwait(false);
        var changed = await IdentityDb.ExecuteAsync(c, tx, """
            update doc.printers set name = $2, kind = $3, location_id = $4, routes = $5::jsonb, api_client_id = $6, is_active = $7, updated_at = $8, updated_by = $9, row_version = row_version + 1
            where id = $1 and row_version = $10
            """, cancellationToken, id, write.Name.Trim(), write.Kind, write.LocationId, JsonSerializer.Serialize(write.Routes ?? []), write.ApiClientId, write.IsActive, now, actor.UserId, write.RowVersion ?? 0).ConfigureAwait(false);
        if (changed != 1)
        {
            throw new DocumentException(Stale, 409);
        }

        await LogAsync(c, tx, PrintersTable, id, null, "update", now, [("api_client_id", before.ApiClientId, write.ApiClientId, false), ("routes", JsonSerializer.Serialize(before.Routes), JsonSerializer.Serialize(write.Routes ?? []), false), ("is_active", before.IsActive, write.IsActive, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (await PrintersAsync(c, null, id, cancellationToken).ConfigureAwait(false))[0];
    }

    private static async Task CheckAsync(NpgsqlConnection c, NpgsqlTransaction tx, string code, PrinterWrite write, CancellationToken ct)
    {
        if (!CodePattern().IsMatch(code) || string.IsNullOrWhiteSpace(write.Name) || write.Name.Length > 100 || !Kinds.Contains(write.Kind, StringComparer.Ordinal)
            || (write.Routes?.Any(r => string.IsNullOrWhiteSpace(r) || r.Length > 100) ?? false)
            || (write.LocationId is { } place && !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.locations where id = $1 and not is_deleted)", ct, place).ConfigureAwait(false))
            || !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.api_clients where id = $1 and revoked_at is null and not is_deleted and status = 'active' and $2 = any(scopes))",
                ct, write.ApiClientId, PrintPermissions.Agent).ConfigureAwait(false))
        {
            throw new DocumentException(Invalid);
        }
    }

    // ------------------------------------------------------------------ jobs

    public async Task<IReadOnlyList<PrintJobView>> JobsAsync(string? status, int offset, int limit, CancellationToken cancellationToken)
    {
        await RequireAsync(PrintPermissions.JobsRead, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var companies = new List<Guid>();
        await using (var command = IdentityDb.Command(c, null, "select distinct company_id from doc.print_jobs"))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                companies.Add(r.GetGuid(0));
            }
        }

        var covered = new List<Guid>();
        foreach (var company in companies)
        {
            if (await caller.CoversCompanyAsync(PrintPermissions.JobsRead, company, cancellationToken).ConfigureAwait(false))
            {
                covered.Add(company);
            }
        }

        return await ReadJobsAsync(c, null, "j.company_id = any($1) and ($2::text is null or j.status = $2) order by j.created_at desc, j.id offset $3 limit $4",
            cancellationToken, covered.ToArray(), (object?)status ?? DBNull.Value, Math.Max(0, offset), Math.Clamp(limit, 1, 200)).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrintJobView>> PrintAsync(PrintRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(PrintPermissions.JobsCreate, cancellationToken).ConfigureAwait(false);
        var owners = request.OwnerIds?.Distinct().ToList() ?? [];
        var stored = request.GeneratedDocumentIds?.Distinct().ToList() ?? [];
        var count = stored.Count > 0 ? stored.Count : owners.Count;
        if (count is 0 or > MaxBatch || request.Copies is < 1 or > 99 || (stored.Count > 0 ? owners.Count > 0 || request.TemplateId is not null : request.TemplateId is null))
        {
            throw new DocumentException(Invalid);
        }

        // Everything that can be refused is checked before anything is made or queued (review S1.74 part c2 M4): a refusal leaves no job behind.
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var rows = new List<(GeneratedRow Row, PrinterView Printer)>();
        if (stored.Count > 0)
        {
            foreach (var id in stored)
            {
                var row = await GeneratedRow.FindAsync(c, null, id, cancellationToken).ConfigureAwait(false);
                if (row is null || !await caller.CoversCompanyAsync(PrintPermissions.JobsCreate, row.CompanyId, cancellationToken).ConfigureAwait(false)
                    || await attachments.GetAsync(row.FileId, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw new DocumentException(NotFound, 404);
                }

                RequirePrintable(row.OwnerType);
                var printer = await RouteAsync(c, request.PrinterId, request.LocationId, row, cancellationToken).ConfigureAwait(false);
                if (printer.Kind == "label")
                {
                    throw new DocumentException(NoPrinter, 409); // a label is made for the label printer, with its values made safe (M5)
                }

                rows.Add((row, printer));
            }
        }
        else
        {
            var template = await TemplateOfAsync(c, request.TemplateId!.Value, cancellationToken).ConfigureAwait(false);
            var provider = providers.FirstOrDefault(p => p.EntityType == template.EntityType) ?? throw new DocumentException(Invalid);
            RequirePrintable(template.EntityType);
            var printers = new List<(Guid Owner, PrinterView Printer)>();
            foreach (var owner in owners)
            {
                var data = await provider.LoadAsync(owner, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(NotFound, 404);
                if (!await caller.CoversCompanyAsync(PrintPermissions.JobsCreate, data.CompanyId, cancellationToken).ConfigureAwait(false))
                {
                    throw new DocumentException(DocumentErrors.Forbidden, 403);
                }

                var probe = new GeneratedRow(Guid.Empty, data.CompanyId, template.VersionId, template.EntityType, owner, Guid.Empty);
                printers.Add((owner, await RouteAsync(c, request.PrinterId, request.LocationId, probe, cancellationToken).ConfigureAwait(false)));
            }

            foreach (var (owner, printer) in printers)
            {
                // The template service checks the record, the salary right and the access log exactly as for any document.
                var document = await templates.GenerateAsync(new GenerateRequest(request.TemplateId!.Value, owner, StoreText: true, request.Draft, Label: printer.Kind == "label"), cancellationToken).ConfigureAwait(false);
                var row = await GeneratedRow.FindAsync(c, null, document.Id, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(Invalid); // a kind that is not stored cannot be printed
                rows.Add((row, printer));
            }
        }

        // The copies first, then every job in one transaction.
        var copies = new List<(GeneratedRow Row, PrinterView Printer, Guid Job, Guid File)>();
        try
        {
            foreach (var (row, printer) in rows)
            {
                var job = Guid.CreateVersion7(clock.UtcNow);
                copies.Add((row, printer, job, await SpoolAsync(row, job, cancellationToken).ConfigureAwait(false)));
            }

            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (row, printer, job, file) in copies)
            {
                await InsertJobAsync(c, tx, job, row, printer, file, request.Copies, null, null, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // No job was written, so nothing would ever end these copies (re-check of review S1.74 part c2, R1). A crash here is the clean-up job's.
            await DiscardAsync(copies.Select(x => x.File)).ConfigureAwait(false);
            throw;
        }

        return await ReadJobsAsync(c, null, "j.id = any($1) order by j.created_at, j.id", cancellationToken, copies.Select(x => x.Job).ToArray()).ConfigureAwait(false);
    }

    public async Task<PrintJobView> CancelAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await RequireAsync(PrintPermissions.JobsCreate, cancellationToken).ConfigureAwait(false);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var job = (await ReadJobsAsync(c, null, "j.id = $1", cancellationToken, jobId).ConfigureAwait(false)).FirstOrDefault();
        if (job is null || !await caller.CoversCompanyAsync(PrintPermissions.JobsCreate, job.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(NotFound, 404);
        }

        if (!await EndAsync(c, jobId, job.CompanyId, Cancelled, actor.UserId, clock.UtcNow, spool, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(Stale, 409);
        }

        return (await ReadJobsAsync(c, null, "j.id = $1", cancellationToken, jobId).ConfigureAwait(false))[0];
    }

    /// <summary>Fails an unfinished job with a reason and destroys its copy (review S1.74 part c2 H1). False when it had already ended.</summary>
    internal static async Task<bool> EndAsync(NpgsqlConnection c, Guid jobId, Guid company, string errorCode, Guid by, DateTimeOffset now, ExportFiles spool, CancellationToken ct)
    {
        Guid? file = null;
        await using (var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            await using (var command = IdentityDb.Command(c, tx, "select spool_file_id from doc.print_jobs where id = $1 and status in ('queued', 'taken') for update", jobId))
            await using (var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                if (!await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    return false;
                }

                file = r.IsDBNull(0) ? null : r.GetGuid(0);
            }

            await IdentityDb.ExecuteAsync(c, tx, "update doc.print_jobs set status = 'failed', error_code = $2, finished_at = $3, spool_file_id = null, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                ct, jobId, errorCode, now, by).ConfigureAwait(false);
            await OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(JobsTable, jobId, company, "update", now, by, [("status", null, "failed", false), ("error_code", null, errorCode, false)])], ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        if (file is { } copy)
        {
            await spool.PurgeAsync(copy, by, ct).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<PrintJobView> ReprintAsync(Guid jobId, ReprintRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await RequireAsync(PrintPermissions.JobsCreate, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500 || request.Copies is < 1 or > 99)
        {
            throw new DocumentException(Invalid);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var job = (await ReadJobsAsync(c, null, "j.id = $1", cancellationToken, jobId).ConfigureAwait(false)).FirstOrDefault();
        if (job is null || !await caller.CoversCompanyAsync(PrintPermissions.JobsCreate, job.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            throw new DocumentException(NotFound, 404);
        }

        var row = await GeneratedRow.FindAsync(c, null, job.GeneratedDocumentId, cancellationToken).ConfigureAwait(false) ?? throw new DocumentException(Gone, 410);
        var printer = await RouteAsync(c, request.PrinterId ?? job.PrinterId, null, row, cancellationToken).ConfigureAwait(false);
        if (printer.Kind == "label" && (await PrintersAsync(c, null, job.PrinterId, cancellationToken).ConfigureAwait(false))[0].Kind != "label")
        {
            throw new DocumentException(NoPrinter, 409); // its values were not made safe for a label printer (M5)
        }

        var id = Guid.CreateVersion7(clock.UtcNow);
        var file = await SpoolAsync(row, id, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await InsertJobAsync(c, tx, id, row, printer, file, request.Copies, jobId, request.Reason.Trim(), cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DiscardAsync([file]).ConfigureAwait(false);
            throw;
        }

        return (await ReadJobsAsync(c, null, "j.id = $1", cancellationToken, id).ConfigureAwait(false))[0];
    }

    private static async Task<PrinterView> RouteAsync(NpgsqlConnection c, Guid? printerId, Guid? locationId, GeneratedRow row, CancellationToken ct)
    {
        var printers = (await PrintersAsync(c, null, printerId, ct).ConfigureAwait(false)).Where(p => p.IsActive).ToList();
        // A printer standing at a location takes only its company's documents (L4).
        var places = await LocationsOfAsync(c, row.CompanyId, ct).ConfigureAwait(false);
        printers = printers.Where(p => p.LocationId is not { } at || places.Contains(at)).ToList();
        if (printerId is not null)
        {
            return printers.Count == 1 ? printers[0] : throw new DocumentException(NoPrinter, 409);
        }

        var code = await IdentityDb.ScalarAsync<string>(c, null, "select t.code from doc.template_versions v join doc.templates t on t.id = v.template_id where v.id = $1", ct, row.TemplateVersionId).ConfigureAwait(false);
        return printers.Where(p => p.Routes.Contains(code!, StringComparer.OrdinalIgnoreCase) || p.Routes.Contains(row.OwnerType, StringComparer.Ordinal))
            .Where(p => p.LocationId is null || p.LocationId == locationId)
            .OrderByDescending(p => p.LocationId is not null).ThenByDescending(p => p.Routes.Contains(code!, StringComparer.OrdinalIgnoreCase)).ThenBy(p => p.Code, StringComparer.Ordinal)
            .FirstOrDefault() ?? throw new DocumentException(NoPrinter, 409);
    }

    private void RequirePrintable(string ownerType)
    {
        if (!providers.Any(p => p.EntityType == ownerType && p is IPrintableDocuments))
        {
            throw new DocumentException(NotPrintable, 409);
        }
    }

    private static async Task<HashSet<Guid>> LocationsOfAsync(NpgsqlConnection c, Guid company, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, null, "select id from org.locations where company_id = $1 and not is_deleted", company);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var ids = new HashSet<Guid>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(r.GetGuid(0));
        }

        return ids;
    }

    /// <summary>Destroys copies that no job was written for, also when the caller has gone.</summary>
    private async Task DiscardAsync(IEnumerable<Guid> files)
    {
        foreach (var file in files)
        {
            await spool.PurgeAsync(file, actor.UserId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Copies the document's file (read with the caller's own rights) to the spool.</summary>
    private async Task<Guid> SpoolAsync(GeneratedRow row, Guid job, CancellationToken ct)
    {
        AttachmentContent content;
        try
        {
            content = await attachments.DownloadAsync(row.FileId, ct).ConfigureAwait(false);
        }
        catch (DocumentException ex) when (ex.Status is 404 or 410)
        {
            throw new DocumentException(Gone, 410); // removed by retention: it cannot be printed again
        }

        return await spool.StoreAsync(content.Content, content.FileName, content.ContentType, row.CompanyId, job, clock.UtcNow + Keep, ct, OwnerType, "print").ConfigureAwait(false);
    }

    private async Task InsertJobAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, GeneratedRow row, PrinterView printer, Guid file, int copies, Guid? reprintOf, string? reason, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into doc.print_jobs (id, company_id, printer_id, generated_document_id, spool_file_id, copies, attempts, reprint_of_id, reprint_reason, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 0, $7, $8, 'queued', $9, $10, $9, $10)
            """, ct, id, row.CompanyId, printer.Id, row.Id, file, copies, reprintOf, reason, now, actor.UserId).ConfigureAwait(false);
        // The reason is free text and may name a person, so the change log says only that one was given (L9); the job keeps the text.
        await LogAsync(c, tx, JobsTable, id, row.CompanyId, "create", now, [("printer_id", null, printer.Id, false), ("generated_document_id", null, row.Id, false), ("copies", null, copies, false),
            ("reprint_of_id", null, reprintOf, false), ("reprint_reason", null, reason is null ? null : "given", false)], ct).ConfigureAwait(false);
    }

    private static async Task<(Guid VersionId, string Code, string EntityType)> TemplateOfAsync(NpgsqlConnection c, Guid templateId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, null, "select active_version_id, code, entity_type from doc.templates where id = $1 and is_active and active_version_id is not null", templateId);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? (r.GetGuid(0), r.GetString(1), r.GetString(2)) : throw new DocumentException(NotFound, 404);
    }

    // ------------------------------------------------------------------ the agent

    public async Task<AgentJob?> ClaimAsync(CancellationToken cancellationToken)
    {
        var agent = await AgentAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, """
            update doc.print_jobs set status = 'taken', taken_at = $2, attempts = attempts + 1, updated_at = $2, row_version = row_version + 1
            where id = (select j.id from doc.print_jobs j join doc.printers p on p.id = j.printer_id
                        where p.api_client_id = $1 and p.is_active and j.attempts < $3 and j.created_at > $5 and (j.status = 'queued' or (j.status = 'taken' and j.taken_at < $4 and p.kind <> 'cheque'))
                        order by j.created_at, j.id for update of j skip locked limit 1)
            returning id, printer_id, copies
            """, agent, now, MaxAttempts, now - Lease, now - Keep);
        Guid id, printerId;
        int copies;
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            (id, printerId, copies) = (r.GetGuid(0), r.GetGuid(1), r.GetInt32(2));
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var printer = (await PrintersAsync(c, null, printerId, cancellationToken).ConfigureAwait(false))[0];
        var type = await IdentityDb.ScalarAsync<string>(c, null, "select f.content_type from doc.print_jobs j join doc.files f on f.id = j.spool_file_id where j.id = $1", cancellationToken, id).ConfigureAwait(false);
        return new AgentJob(id, printer.Code, printer.Kind, type ?? "application/octet-stream", copies);
    }

    public async Task<AgentContent> ContentAsync(Guid jobId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var (file, status) = await OwnJobAsync(c, null, jobId, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        if (status != "taken" || file is not { } spoolFile
            || !await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.print_jobs where id = $1 and taken_at >= $2 and created_at > $3)", cancellationToken, jobId, now - Lease, now - Keep).ConfigureAwait(false))
        {
            throw new DocumentException(Gone, 410); // the agent's time is over, or the copy is past its date
        }

        string name, type;
        await using (var command = IdentityDb.Command(c, null, "select file_name, content_type from doc.files where id = $1", spoolFile))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new DocumentException(Gone, 410);
            }

            (name, type) = (r.GetString(0), r.GetString(1));
        }

        byte[] content;
        try
        {
            content = await spool.ReadAsync(spoolFile, jobId, cancellationToken, OwnerType).ConfigureAwait(false);
        }
        catch (ExportException)
        {
            throw new DocumentException(Gone, 410); // the copy has been destroyed (L3)
        }

        // The read of a sensitive document by an agent is in the access log (L2), before the content leaves.
        if (await IdentityDb.ScalarAsync<bool>(c, null, "select f.is_sensitive from doc.print_jobs j join doc.generated_documents g on g.id = j.generated_document_id join doc.files f on f.id = g.file_id where j.id = $1", cancellationToken, jobId).ConfigureAwait(false))
        {
            await AuditDb.AppendAccessAsync(c, actor.UserId, JobsTable, jobId, ["content"], "print", 1, audit.CorrelationId, now, cancellationToken).ConfigureAwait(false);
        }

        return new AgentContent(name, type, content);
    }

    public async Task ReportAsync(Guid jobId, AgentResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.ErrorCode is { } given && !ErrorPattern().IsMatch(given))
        {
            throw new DocumentException(Invalid); // a short code only: free text from a printer is never kept
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (file, status) = await OwnJobAsync(c, tx, jobId, cancellationToken).ConfigureAwait(false);
        if (status != "taken")
        {
            throw new DocumentException(Stale, 409);
        }

        var attempts = await IdentityDb.ScalarAsync<int>(c, tx, "select attempts from doc.print_jobs where id = $1", cancellationToken, jobId).ConfigureAwait(false);
        var cheque = await IdentityDb.ScalarAsync<bool>(c, tx, "select p.kind = 'cheque' from doc.print_jobs j join doc.printers p on p.id = j.printer_id where j.id = $1", cancellationToken, jobId).ConfigureAwait(false);
        var next = result.Ok ? "done" : attempts < MaxAttempts && !cheque ? "queued" : "failed"; // a person reprints a cheque, with a reason (L1)
        var finished = next is "done" or "failed";
        await IdentityDb.ExecuteAsync(c, tx, "update doc.print_jobs set status = $2, error_code = $3, finished_at = $4, spool_file_id = case when $5 then null else spool_file_id end, updated_at = $6, row_version = row_version + 1 where id = $1",
            cancellationToken, jobId, next, result.Ok ? null : result.ErrorCode ?? "unknown", finished ? now : (object)DBNull.Value, finished, now).ConfigureAwait(false);
        var company = await IdentityDb.ScalarAsync<Guid>(c, tx, "select company_id from doc.print_jobs where id = $1", cancellationToken, jobId).ConfigureAwait(false);
        await LogAsync(c, tx, JobsTable, jobId, company, "update", now, [("status", "taken", next, false), ("error_code", null, result.Ok ? null : result.ErrorCode ?? "unknown", false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (finished && file is { } done)
        {
            await spool.PurgeAsync(done, actor.UserId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The API client signed in as an agent; a person holds no agent scope.</summary>
    private async Task<Guid> AgentAsync(CancellationToken ct)
    {
        if (!client.IsBound || !await caller.HoldsAsync(PrintPermissions.Agent, ct).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        return client.ClientId;
    }

    private async Task<(Guid? SpoolFile, string Status)> OwnJobAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid jobId, CancellationToken ct)
    {
        var agent = await AgentAsync(ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, "select j.spool_file_id, j.status from doc.print_jobs j join doc.printers p on p.id = j.printer_id where j.id = $1 and p.api_client_id = $2"
            + (tx is null ? string.Empty : " for update of j"), jobId, agent);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? (r.IsDBNull(0) ? null : r.GetGuid(0), r.GetString(1)) : throw new DocumentException(NotFound, 404);
    }

    // ------------------------------------------------------------------ rows

    private async Task RequireAsync(string permission, CancellationToken ct)
    {
        if (!await caller.HoldsAsync(permission, ct).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }
    }

    private async Task RequireAllAsync(string permission, CancellationToken ct)
    {
        if (!await caller.CoversCompanyAsync(permission, null, ct).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }
    }

    private Task<int> LogAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid id, Guid? company, string action, DateTimeOffset now,
        IEnumerable<(string Field, object? Before, object? After, bool Redacted)> fields, CancellationToken ct) =>
        OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(table, id, company, action, now, actor.UserId, fields)], ct);

    private static async Task<List<PrinterView>> PrintersAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid? id, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select id, code, name, kind, location_id, routes::text, api_client_id, is_active, row_version from doc.printers where $1::uuid is null or id = $1 order by code", (object?)id ?? DBNull.Value);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<PrinterView>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new PrinterView(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4), JsonSerializer.Deserialize<List<string>>(r.GetString(5))!, r.GetGuid(6), r.GetBoolean(7), r.GetInt64(8)));
        }

        return list;
    }

    private static async Task<List<PrintJobView>> ReadJobsAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string where, CancellationToken ct, params object[] args)
    {
        await using var command = IdentityDb.Command(c, tx, "select j.id, j.company_id, j.printer_id, p.code, j.generated_document_id, j.status, j.copies, j.attempts, j.error_code, j.reprint_of_id, j.reprint_reason, j.created_at, j.finished_at "
            + "from doc.print_jobs j join doc.printers p on p.id = j.printer_id where " + where, args);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var list = new List<PrintJobView>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new PrintJobView(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetGuid(4), r.GetString(5), r.GetInt32(6), r.GetInt32(7),
                r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetGuid(9), r.IsDBNull(10) ? null : r.GetString(10), r.GetFieldValue<DateTimeOffset>(11),
                r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12)));
        }

        return list;
    }
}
