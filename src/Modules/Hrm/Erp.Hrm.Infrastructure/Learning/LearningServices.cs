using Erp.Hrm.Application.Learning;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Learning;

/// <summary>
/// Registers learning of slice S1.50a (called from the HR employment registration of each host): the approval outcome handler of enrolments (decided in the
/// API host, escalated in the worker) and the file owner for both hosts; the learning service for the API host.
/// </summary>
public static class LearningServices
{
    public static IServiceCollection AddHrmLearning(this IServiceCollection services)
    {
        services.AddScoped<IWorkflowOutcomeHandler, EnrolmentHandler>();
        services.AddScoped<IAttachmentOwner, LearningFileOwner>();
        return services;
    }

    public static IServiceCollection AddHrmLearningApi(this IServiceCollection services)
    {
        services.TryAddScoped<ILearningService, LearningService>();
        return services;
    }
}
