using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Infrastructure.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;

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
        services.AddPlainExport(sp => new CompanyFundExportReader(sp, workers: false), new PlainTable("hrm.company_contributions"), new PlainTable("hrm.company_contribution_shares")); // R-3204
        return services;
    }
}
