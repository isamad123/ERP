using Erp.Hrm.Application.Checklists;
using Erp.Kernel.Contracts.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// The file owners the worker host needs only for the copy of all data (slice G19, R-3370): the job asks the record of every file whether the person who asked for the copy may read it. An owner that is not
/// registered in the worker would leave its files out of every copy, so <c>HrContractRegistrationTests</c> fails until it is added here (or by its area's own worker registration).
/// </summary>
public static class CopiedFileOwners
{
    public static IServiceCollection AddHrmCopiedFileOwners(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<VaultAccess>();
        services.TryAddScoped<Letters.LetterAccess>();
        services.TryAddScoped<Letters.LetterIssuing>();
        services.TryAddScoped<Publications.PublicationUploading>();
        services.TryAddScoped<Payroll.Payments.PaymentFiles>();
        services.TryAddScoped<Checklists.ChecklistLauncher>();
        services.TryAddScoped<IChecklistService, Checklists.ChecklistService>();
        services.TryAddEnumerable(
        [
            ServiceDescriptor.Scoped<IAttachmentOwner, EmployeeDocumentAttachmentOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, Letters.LetterAttachmentOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, SelfService.PersonPhotoAttachmentOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, Publications.PublicationAttachmentOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, Checklists.ChecklistItemFileOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, Payroll.Payments.PaymentFileOwner>(),
            ServiceDescriptor.Scoped<IAttachmentOwner, Compliance.ComplianceFileOwner>(),
        ]);
        return services;
    }
}
