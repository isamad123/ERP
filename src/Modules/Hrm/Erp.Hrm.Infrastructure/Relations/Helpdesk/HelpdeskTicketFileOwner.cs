using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Kernel.Contracts.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>
/// The files of a helpdesk ticket (G14, R-3693; FR-HRM-MOB-101; owner type <c>hrm.helpdesk_tickets</c>): exactly the people who read the ticket, its requester and the agents of its queue, read
/// and add them, until it is closed or merged. There is no internal file: what an agent adds the requester sees. The helpdesk is asked only when a ticket's file is.
/// </summary>
internal sealed class HelpdeskTicketFileOwner(IServiceProvider services) : IAttachmentOwner, ISensitiveFilesOwner, IImageMetadataStrippingOwner
{
    public string OwnerType => HelpdeskNames.TicketFiles;

    public bool FilesAreSensitive => true;

    public bool StripsImageMetadata => true;

    public Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken) =>
        ((HelpdeskService)services.GetRequiredService<IHelpdeskService>()).FileAccessAsync(ownerId, cancellationToken);
}
