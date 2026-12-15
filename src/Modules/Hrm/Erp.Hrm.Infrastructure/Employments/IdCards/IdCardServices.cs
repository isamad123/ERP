using Erp.Hrm.Application.Employments;
using Erp.Kernel.Contracts.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>Registration of ID cards (slice S1.73a, FR-HRM-EMP-14): the services, the template data and the file owner (the API host).</summary>
public static class IdCardServices
{
    public static IServiceCollection AddHrmIdCards(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IdCardIssuing>();
        services.AddScoped<IdCardPrinter>();
        services.AddScoped<IIdCardService, IdCardService>();
        services.AddScoped<IIdCardVerifier, IdCardVerifier>();
        services.AddScoped<IAttachmentOwner, IdCardAttachmentOwner>();
        services.AddScoped<ITemplateDataProvider, IdCardDataProvider>();
        return services;
    }
}
