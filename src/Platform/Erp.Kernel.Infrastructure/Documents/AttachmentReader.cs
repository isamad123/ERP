using Erp.Kernel.Application.Documents;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>A module's read of a stored file (slice S1.40b): the attachment download with its own refusals shown as <see cref="AttachmentUploadException"/>.</summary>
internal sealed class AttachmentReader(IAttachmentService attachments) : IAttachmentReader
{
    public async Task<AttachmentContent> ReadAsync(Guid fileId, CancellationToken cancellationToken)
    {
        try
        {
            return await attachments.DownloadAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentException ex)
        {
            throw new AttachmentUploadException(ex.Message, ex.Status);
        }
    }
}
