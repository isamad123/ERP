using Erp.Hrm.Application.SelfService;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>Registration of the employee portal (slice S1.26a).</summary>
public static class SelfServiceServices
{
    /// <summary>The portal service (the API host).</summary>
    public static IServiceCollection AddHrmSelfService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IMeService, MeService>();
        return services;
    }

    /// <summary>The approval end of change requests (both hosts: decided in the API host, escalated in the worker).</summary>
    public static IServiceCollection AddHrmSelfServiceOutcome(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWorkflowOutcomeHandler, ChangeRequestHandler>();
        return services;
    }
}
