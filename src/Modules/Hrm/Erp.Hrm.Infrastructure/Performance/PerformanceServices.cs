using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Infrastructure.Performance.Reviews;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Performance;

/// <summary>
/// Registers performance of slice S1.49a (called from the HR employment registration of each host): the approval outcome handler of goals (decided in the API host, escalated in the
/// worker) and the evidence file owner for both hosts; the performance service for the API host; the phase reminder job for the worker host.
/// </summary>
public static class PerformanceServices
{
    public static IServiceCollection AddHrmPerformance(this IServiceCollection services)
    {
        services.AddScoped<IWorkflowOutcomeHandler, GoalHandler>();
        services.AddScoped<IAttachmentOwner, PerformanceFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, ReviewSignoffHandler>();
        services.AddScoped<IWorkflowOutcomeHandler, Talent.CalibrationHandler>(); // S1.73c: the end of a rating calibration
        services.AddSingleton<IAuditAnonymity, ReviewAuditAnonymity>();
        return services;
    }

    public static IServiceCollection AddHrmPerformanceApi(this IServiceCollection services)
    {
        services.TryAddScoped<IPerformanceService, PerformanceService>();
        services.TryAddScoped<ReviewService>();
        services.TryAddScoped<IReviewService>(sp => sp.GetRequiredService<ReviewService>());
        services.TryAddScoped<IReviewOutcomes>(sp => sp.GetRequiredService<ReviewService>());
        services.TryAddScoped<ITalentService, Talent.TalentService>(); // S1.73c calibration, talent grid, feedback, check-ins, improvement plans
        services.TryAddScoped<IPlanningService, Planning.PlanningService>(); // S1.73d headcount plans and succession
        return services;
    }

    /// <summary>The phase reminder job (the worker host).</summary>
    public static IServiceCollection AddHrmPerformanceWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, PhaseReminderJob>();
        return services;
    }
}
