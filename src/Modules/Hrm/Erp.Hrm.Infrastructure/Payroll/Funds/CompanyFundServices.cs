using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll.Funds;

/// <summary>Registration of the company-level funds of slice S1.54d (both hosts: the API serves the screens, the worker makes export files as the requester).</summary>
public static class CompanyFundServices
{
    public static IServiceCollection AddHrmCompanyFunds(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(ICompanyFundService)))
        {
            return services;
        }

        services.TryAddScoped<ICompanyFundService, CompanyFundService>();
        services.AddScoped<IAttachmentOwner, CompanyFundFileOwner>();
        services.AddScoped<IExportRowReader>(sp => new CompanyFundExportReader(sp, workers: true));
        services.AddScoped<IExportRowReader>(sp => new CompanyFundExportReader(sp, workers: false));
        return services;
    }
}
