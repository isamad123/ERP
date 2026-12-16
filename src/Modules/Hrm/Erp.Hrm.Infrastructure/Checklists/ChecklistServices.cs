using Erp.Hrm.Application.Checklists;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>Registration of checklists (slice S1.25a).</summary>
public static class ChecklistServices
{
    /// <summary>The template and checklist services (the API host).</summary>
    public static IServiceCollection AddHrmChecklists(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ChecklistLauncher>();
        services.AddScoped<IChecklistTemplateService, ChecklistTemplateService>();
        services.AddScoped<IChecklistService, ChecklistService>();
        services.AddScoped<IOnboardingService, Onboarding.OnboardingService>(); // S1.73b: buddy and pre-boarding (ONB-02, ONB-10)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, ChecklistItemFileOwner>()); // S1.70b: evidence on an exit checklist item (ONB-15)
        return services;
    }

    /// <summary>The hire consumer and the reminder job (the worker host).</summary>
    public static IServiceCollection AddHrmChecklistsWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IEventConsumer, ChecklistHireConsumer>();
        services.AddSingleton<IJobHandler, ChecklistReminderJob>();
        return services;
    }
}
