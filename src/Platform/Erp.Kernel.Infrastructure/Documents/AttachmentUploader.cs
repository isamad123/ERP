using Erp.Kernel.Application.Documents;
using Erp.Kernel.Contracts.Documents;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>The module-facing way to store a file (<see cref="IAttachmentUploader"/>, slice S1.24c): the attachment service with its refusals as <see cref="AttachmentUploadException"/>.</summary>
internal sealed class AttachmentUploader(IAttachmentService attachments) : IAttachmentUploader
{
    public async Task<AttachmentInfo> UploadAsync(AttachmentUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            return await attachments.UploadAsync(upload, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentException ex)
        {
            throw new AttachmentUploadException(ex.Message, ex.Status);
        }
    }
}
