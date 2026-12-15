using Erp.Hrm.Application.Relations;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>Registration of employee-relations cases (slice S1.72a).</summary>
public static class CaseServices
{
    /// <summary>Both hosts: the case type and case services, the end of a case decision (the worker decides on escalation, S1.53b R-576) and the owner of a case's files.</summary>
    public static IServiceCollection AddHrmCases(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<CaseCalendar>();
        services.TryAddScoped<ICaseTypeService, CaseTypeService>();
        services.TryAddScoped<ICaseService, CaseService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, CaseDecisionHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, CaseFileOwner>());
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmCases"/> and the jobs <c>hrm.case_chain_verify</c> and <c>hrm.case_deadlines</c>.</summary>
    public static IServiceCollection AddHrmCasesWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmCases();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseChainVerifyJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseDeadlineJob>());
        return services;
    }
}
