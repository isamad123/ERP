using Erp.Hrm.Application.Publications;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>Registration of policy publications (slice S1.24c).</summary>
public static class PublicationServices
{
    /// <summary>The service, the owner of its files and the report export (the API host).</summary>
    public static IServiceCollection AddHrmPublications(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<PublicationUploading>();
        services.AddScoped<PublicationService>();
        services.AddScoped<IPublicationService>(sp => sp.GetRequiredService<PublicationService>());
        services.AddScoped<IAttachmentOwner, PublicationAttachmentOwner>();
        services.AddScoped<IExportRowReader, PublicationExportReader>();
        return services;
    }

    /// <summary>The daily audience and reminder job and the report's export reader (the worker host).</summary>
    public static IServiceCollection AddHrmPublicationsWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, PublicationDailyJob>();
        services.AddScoped<PublicationUploading>();
        services.AddScoped<PublicationService>(); // the report's export reader asks as the requester
        services.AddScoped<IExportRowReader, PublicationExportReader>();
        return services;
    }
}
