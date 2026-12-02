using Erp.Hrm.Application.Learning;
using Erp.Hrm.Infrastructure.Learning.Training;
using Erp.Kernel.Contracts.Jobs;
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

    /// <summary>The daily job of required training and certification reminders (the worker host, S1.50b).</summary>
    public static IServiceCollection AddHrmLearningWorker(this IServiceCollection services)
    {
        services.AddSingleton<IJobHandler, TrainingDailyJob>();
        return services;
    }

    public static IServiceCollection AddHrmLearningApi(this IServiceCollection services)
    {
        services.TryAddScoped<ILearningService, LearningService>();
        services.TryAddScoped<ITrainingService, TrainingService>(); // S1.50b
        services.TryAddScoped<IBondService, Bonds.BondService>(); // S1.50b item 7
        return services;
    }
}
