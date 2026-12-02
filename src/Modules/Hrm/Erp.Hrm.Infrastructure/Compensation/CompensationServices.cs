using Erp.Hrm.Application.Compensation;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>Registers the compensation services of slice S1.44a (bands, increment cycles, benefits) for the API host.</summary>
public static class CompensationServices
{
    public static IServiceCollection AddHrmCompensation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IBandService, BandService>();
        return services;
    }
}
