using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Documents;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>A generated document as the delivery and print services read it.</summary>
internal sealed record GeneratedRow(Guid Id, Guid CompanyId, Guid TemplateVersionId, string OwnerType, Guid OwnerId, Guid FileId, string? Mark = null, Guid? SignedFromId = null)
{
    public static async Task<GeneratedRow?> FindAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select id, company_id, template_version_id, owner_type, owner_id, file_id, mark, signed_from_id from doc.generated_documents where id = $1", id);
        await using var r = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await r.ReadAsync(ct).ConfigureAwait(false) ? new GeneratedRow(r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetGuid(4), r.GetGuid(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetGuid(7)) : null;
    }
}

/// <summary>
/// Sends and signs generated documents (FR-KRN-DOC-07, R-1712). The caller must be able to read the file under the record's own rules. A document is
/// sent only to the people its record type names (the message is a notice with a link: no content and no attachment leaves by e-mail).
/// </summary>
public sealed class DocumentDeliveryService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller, IAttachmentService attachments,
    IEnumerable<ITemplateDataProvider> providers, IEnumerable<IDocumentSigner> signers, IRecordFiles files,
    IEnumerable<IAttachmentOwner> owners) : IDocumentDeliveries
{
    public const string EventType = "kernel.doc.document_sent";
    public const string NotFound = "errors.data.not_found";
    public const string NoRecipients = "errors.doc.no_recipients";
    public const string SigningUnavailable = "errors.doc.signing_unavailable";
    public const string NotPdf = "errors.doc.not_pdf";
    public const string NotSignable = "errors.doc.not_signable";
    public const string HoldReason = "Signed document";

    public async Task<int> SendAsync(Guid generatedDocumentId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var row = await ReadableAsync(c, generatedDocumentId, PrintPermissions.Send, cancellationToken).ConfigureAwait(false);
        var provider = providers.FirstOrDefault(p => p.EntityType == row.OwnerType) as IDocumentRecipients;
        var recipients = provider is null ? null : await provider.RecipientsAsync(row.OwnerId, cancellationToken).ConfigureAwait(false);
        if (recipients is not { UserIds.Count: > 0 })
        {
            throw new DocumentException(NoRecipients, 409);
        }

        var now = clock.UtcNow;
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new { document_type = row.OwnerType, company_id = row.CompanyId, recipients = recipients.UserIds, link = recipients.Link });
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into doc.outbox_messages (id, occurred_at, event_type, aggregate_type, aggregate_id, payload, headers, published_at)
            values ($1, $2, $3, 'doc.generated_document', $4, $5::jsonb, $6::jsonb, null)
            """, cancellationToken, Guid.CreateVersion7(now), now, EventType, row.Id, payload, JsonSerializer.Serialize(new { actor = actor.UserId })).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return recipients.UserIds.Count;
    }

    public async Task<GeneratedDocumentInfo> SignAsync(Guid generatedDocumentId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var row = await ReadableAsync(c, generatedDocumentId, PrintPermissions.Sign, cancellationToken).ConfigureAwait(false);
        var signer = signers.FirstOrDefault() ?? throw new DocumentException(SigningUnavailable, 409);
        var original = await attachments.DownloadAsync(row.FileId, cancellationToken).ConfigureAwait(false);
        if (original.ContentType != "application/pdf")
        {
            throw new DocumentException(NotPdf, 409);
        }

        // A draft is not signed, nor a signed copy, nor a document that has one (review S1.74 part c2 M3).
        if (row.Mark == DocumentMarks.Draft || row.SignedFromId is not null
            || await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from doc.generated_documents where signed_from_id = $1)", cancellationToken, row.Id).ConfigureAwait(false))
        {
            throw new DocumentException(NotSignable, 409);
        }

        // Asked before the adapter signs: a record that takes no new file cannot keep a signed copy (re-check R4).
        var owner = owners.FirstOrDefault(o => string.Equals(o.OwnerType, row.OwnerType, StringComparison.Ordinal));
        if (owner is null || await owner.AccessAsync(row.OwnerId, cancellationToken).ConfigureAwait(false) is not { CanWrite: true })
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        var signed = await signer.SignAsync(original.Content, row.CompanyId, cancellationToken).ConfigureAwait(false);
        if (signed.Content.AsSpan().SequenceEqual(original.Content))
        {
            throw new DocumentException(NotSignable, 409); // an adapter that changes nothing has signed nothing
        }

        bool sensitive;
        string? kind;
        await using (var command = IdentityDb.Command(c, null, "select is_sensitive, document_type from doc.files where id = $1", row.FileId))
        await using (var r = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            await r.ReadAsync(cancellationToken).ConfigureAwait(false);
            (sensitive, kind) = (r.GetBoolean(0), r.IsDBNull(1) ? null : r.GetString(1));
        }

        var now = clock.UtcNow;
        var name = string.Create(CultureInfo.InvariantCulture, $"signed-{row.Id.ToString("N")[..8]}-{now:yyyyMMdd}.pdf");
        // The signed copy keeps the kind of its original, so its retention rule applies, and is held so it cannot be replaced or removed (M2).
        var file = await attachments.UploadAsync(new AttachmentUpload(row.OwnerType, row.OwnerId, name, signed.Content, kind, null, sensitive, null), cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7(now);
        var evidence = JsonSerializer.Serialize(new { provider = signed.Provider, signer = signed.Signer, signedAt = signed.SignedAt, reference = signed.Reference });
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into doc.generated_documents (id, company_id, template_version_id, owner_type, owner_id, file_id, is_password_protected, created_at, created_by, mark, signed_from_id, signature)
            values ($1, $2, $3, $4, $5, $6, false, $7, $8, $9, $10, $11::jsonb)
            """, cancellationToken, id, row.CompanyId, row.TemplateVersionId, row.OwnerType, row.OwnerId, file.Id, now, actor.UserId, (object?)row.Mark ?? DBNull.Value, row.Id, evidence).ConfigureAwait(false);
        await files.HoldAsync([file.Id], HoldReason, tx, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new GeneratedDocumentInfo(id, row.TemplateVersionId, row.OwnerType, row.OwnerId, file.Id, "pdf", null, now);
    }

    /// <summary>The document, if the caller holds the permission for its company and may read its file; otherwise it does not exist for them.</summary>
    private async Task<GeneratedRow> ReadableAsync(NpgsqlConnection c, Guid id, string permission, CancellationToken ct)
    {
        var row = await GeneratedRow.FindAsync(c, null, id, ct).ConfigureAwait(false);
        if (!await caller.HoldsAsync(permission, ct).ConfigureAwait(false))
        {
            throw new DocumentException(DocumentErrors.Forbidden, 403);
        }

        if (row is null || !await caller.CoversCompanyAsync(permission, row.CompanyId, ct).ConfigureAwait(false) || await attachments.GetAsync(row.FileId, ct).ConfigureAwait(false) is null)
        {
            throw new DocumentException(NotFound, 404);
        }

        return row;
    }
}
