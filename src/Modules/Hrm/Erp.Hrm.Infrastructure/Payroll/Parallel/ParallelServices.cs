using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>Registers the parallel-run tool of slice S1.62a: the services, the legacy file's owner, the sign-off's end, the readiness item and the differences export (both hosts: the export job runs in the worker).</summary>
public static class ParallelServices
{
    public static IServiceCollection AddHrmParallelRuns(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ParallelMatcher>();
        services.AddScoped<ParallelUploading>();
        services.AddScoped<IParallelFacts, ParallelFactsReader>();
        services.AddScoped<IParallelRunService, ParallelRunService>();
        services.AddScoped<IParallelMappingService, ParallelMappingService>();
        services.AddScoped<IAttachmentOwner, ParallelFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, ParallelSignoffHandler>();
        services.AddScoped<IPayReadinessCheck, ParallelReadinessCheck>();
        services.AddScoped<IExportRowReader, ParallelExportReader>();
        return services;
    }
}
