using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.WhatIf;

/// <summary>Registers the what-if simulation of slice S1.75a (both hosts: the export job runs in the worker).</summary>
public static class WhatIfServices
{
    public static IServiceCollection AddHrmWhatIf(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWhatIfService, WhatIfService>();
        services.AddScoped<IExportRowReader, WhatIfExportReader>();
        return services;
    }
}
