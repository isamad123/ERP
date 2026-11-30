using Erp.Hrm.Application.Documents;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>Registration of the employee document vault (slice S1.24a).</summary>
public static class DocumentServices
{
    /// <summary>The vault service and the owner of its files (the API host).</summary>
    public static IServiceCollection AddHrmDocuments(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<VaultAccess>();
        services.AddScoped<IDocumentVaultService, DocumentVaultService>();
        services.AddScoped<IAttachmentOwner, EmployeeDocumentAttachmentOwner>();
        return services;
    }

    /// <summary>The expiry reminder and overdue request jobs (the worker host).</summary>
    public static IServiceCollection AddHrmDocumentsWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, DocumentExpiryReminderJob>();
        services.AddSingleton<IJobHandler, DocumentRequestsDueJob>();
        return services;
    }
}
