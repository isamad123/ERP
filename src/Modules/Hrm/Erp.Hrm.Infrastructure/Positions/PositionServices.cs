using Erp.Hrm.Application.Positions;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Positions;

/// <summary>
/// Registers the position services of slice S1.22a. Both hosts get the outcome handler of the document type
/// <c>hrm.strength_exception</c> (an approval can be decided through either); the API host adds the services behind the endpoints.
/// The document type itself is in the HR workflow manifest (<c>Access/workflow.json</c>), registered with the employment services.
/// </summary>
public static class PositionServices
{
    public static IServiceCollection AddHrmPositions(this IServiceCollection services)
    {
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, StrengthExceptionHandler>();
        services.AddScoped<Kernel.Contracts.Settings.ISettingChangeGuard, OrgModelChangeGuard>();
        services.AddScoped<Kernel.Contracts.Org.IOrgUnitUseGuard, HrmOrgUnitUseGuard>(); // S1.22b: a unit with active posts or people is not switched off
        services.AddScoped<Kernel.Contracts.Jobs.IEventConsumer, OrgStructureConsumer>(); // S1.22b: org.unit_moved becomes hrm.org_structure_changed
        return services;
    }

    /// <summary>The worker host's part (S1.73a): the end of the restructure approval, which the startup check of the workflow registry asks every host for.</summary>
    public static IServiceCollection AddHrmRestructuresWorker(this IServiceCollection services)
    {
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, Restructure.RestructureHandler>();
        return services;
    }

    public static IServiceCollection AddHrmPositionsApi(this IServiceCollection services)
    {
        services.AddScoped<IPositionService, PositionService>();
        services.AddScoped<IJobService, JobService>();
        services.AddScoped<IRestructureService, Restructure.RestructureService>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, Restructure.RestructureHandler>();
        services.AddScoped<IStrengthExceptionService, StrengthExceptionService>();
        services.AddScoped<IStrengthReportService, StrengthReportService>();
        services.AddScoped<IOrgChartService, OrgChartService>();
        return services;
    }
}
