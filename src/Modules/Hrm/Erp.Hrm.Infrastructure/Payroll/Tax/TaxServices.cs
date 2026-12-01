using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// Registers the income tax services of slice S1.36b: the declaration request's end and the two file owners (both hosts: decisions in the API, escalation in the worker),
/// and for the API host the declaration, previous-employer and preview services and the held-change handlers of previous-employer income and table versions.
/// </summary>
public static class TaxServices
{
    public static IServiceCollection AddHrmTax(this IServiceCollection services)
    {
        if (services.Any(d => d.ImplementationType == typeof(TaxDeclarationHandler)))
        {
            return services;
        }

        services.AddScoped<IWorkflowOutcomeHandler, TaxDeclarationHandler>();
        services.AddScoped<IAttachmentOwner, TaxDeclarationFileOwner>();
        services.AddScoped<IAttachmentOwner, PreviousEmployerFileOwner>();
        return services;
    }

    public static IServiceCollection AddHrmTaxApi(this IServiceCollection services)
    {
        services.AddHrmTax();
        services.TryAddScoped<ITaxDeclarationService, TaxDeclarationService>();
        services.TryAddScoped<IPreviousEmployerService, PreviousEmployerService>();
        services.TryAddScoped<ITaxPreviewService, TaxPreviewService>();
        services.AddScoped<IHeldChangeHandler, PreviousEmployerChangeHandler>();
        services.AddScoped<IHeldChangeHandler, TaxTableVersionHandler>();
        services.AddSingleton<Kernel.Contracts.Packs.IPackObjectHandler, StatutoryTablePackHandler>(); // R-405: the pack manager installs statutory table versions
        return services;
    }
}
