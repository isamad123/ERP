using Erp.Hrm.Application.Privacy;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// Registers the privacy tools of slice S1.53a (called from the HR employment registration of each host): the HR personal data source, the planner and the approval
/// ends for both hosts; the service and the exporter for the API host; the job <c>hrm.retention_purge</c> for the worker.
/// </summary>
public static class PrivacyServices
{
    public static IServiceCollection AddHrmPrivacy(this IServiceCollection services)
    {
        services.AddScoped<HrmPersonalData>();
        services.AddScoped<IPersonalDataSource>(sp => sp.GetRequiredService<HrmPersonalData>());
        services.TryAddScoped<PrivacyPlanner>();
        services.AddScoped<Erp.Kernel.Contracts.Documents.IAttachmentOwner, PrivacyCopyOwner>(); // review finding 1: the full copy is the person's own
        services.AddScoped<IWorkflowOutcomeHandler, PrivacyAccessHandler>();
        services.AddScoped<IWorkflowOutcomeHandler, PrivacyErasureHandler>();
        return services;
    }

    public static IServiceCollection AddHrmPrivacyApi(this IServiceCollection services)
    {
        services.TryAddScoped<PrivacyExporter>();
        services.TryAddScoped<IPrivacyService, PrivacyService>();
        return services;
    }

    public static IServiceCollection AddHrmPrivacyWorker(this IServiceCollection services)
    {
        services.AddSingleton<IJobHandler, RetentionPurgeJob>();
        return services;
    }
}
