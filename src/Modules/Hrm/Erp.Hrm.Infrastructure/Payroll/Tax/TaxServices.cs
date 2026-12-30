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
        services.AddScoped<IAttachmentOwner, TaxElectionFileOwner>(); // S1.54d G11 the written election and its proof
        services.TryAddScoped<TaxpayerClassEvaluator>(); // S1.54d G12 the class record (declaration decisions, the job, on demand)
        return services;
    }

    /// <summary>The daily taxpayer class job of the worker host (S1.54d G12).</summary>
    public static IServiceCollection AddHrmTaxWorker(this IServiceCollection services)
    {
        services.AddHrmTax();
        services.AddSingleton<Kernel.Contracts.Jobs.IJobHandler, TaxpayerClassJob>();
        return services;
    }

    public static IServiceCollection AddHrmTaxApi(this IServiceCollection services)
    {
        services.AddHrmTax();
        services.TryAddScoped<ITaxDeclarationService, TaxDeclarationService>();
        services.TryAddScoped<IPreviousEmployerService, PreviousEmployerService>();
        services.TryAddScoped<ITaxPreviewService, TaxPreviewService>();
        services.TryAddScoped<ITaxElectionService, TaxElectionService>(); // S1.54d G11, G12
        services.AddScoped<IHeldChangeHandler, PreviousEmployerChangeHandler>();
        services.AddScoped<IHeldChangeHandler, TaxTableVersionHandler>();
        services.AddScoped<IHeldChangeHandler, TaxTableCorrectionHandler>();
        services.AddSingleton<Kernel.Contracts.Packs.IPackObjectHandler, StatutoryTablePackHandler>(); // R-405: the pack manager installs statutory table versions
        return services;
    }
}
