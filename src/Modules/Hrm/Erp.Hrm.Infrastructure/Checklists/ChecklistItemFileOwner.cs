using Erp.Hrm.Application.Checklists;
using Erp.Kernel.Contracts.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// The files of a checklist item (owner type <c>hrm.checklist_items</c>; slice S1.70b, FR-HRM-ONB-15: the exit checklist and handover tasks on the phone "with evidence"): the person who
/// may complete the item adds a photograph or a document while it is open, and HR reads them within its scope on the checklists. Every file is sensitive (each read is in the access
/// log) and a photograph loses its camera metadata at upload, as task evidence does (S1.67a). No table: the files are the kernel's attachments.
/// </summary>
internal sealed class ChecklistItemFileOwner(IServiceProvider services) : IAttachmentOwner, IImageMetadataStrippingOwner, ISensitiveFilesOwner
{
    public const string Type = "hrm.checklist_items";

    public string OwnerType => Type;

    public bool StripsImageMetadata => true;

    public bool FilesAreSensitive => true;

    public Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken) =>
        ((ChecklistService)services.GetRequiredService<IChecklistService>()).FileAccessAsync(ownerId, cancellationToken);
}
