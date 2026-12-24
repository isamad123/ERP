using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Contracts.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Hrm.Infrastructure.Forms;

public static class FormServices
{
    /// <summary>The form designer and response services of slice S1.48, the sign-off handler and the public contract <see cref="IFormResponseService"/> (R-020).</summary>
    public static IServiceCollection AddHrmForms(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IFormService, FormService>();
        services.AddScoped<FormResponseService>();
        services.AddScoped<IFormResponses>(sp => sp.GetRequiredService<FormResponseService>());
        services.AddScoped<IFormResponseService>(sp => sp.GetRequiredService<FormResponseService>());
        services.AddScoped<IWorkflowOutcomeHandler, FormResponseHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditAnonymity, ExitFormAudit>()); // S1.71c: an exit form's answers never reach the change log
        return services;
    }
}
