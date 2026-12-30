using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Infrastructure.SelfService.Workspaces;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>Registration of the employee portal (slice S1.26a).</summary>
public static class SelfServiceServices
{
    /// <summary>The portal service (the API host).</summary>
    public static IServiceCollection AddHrmSelfService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<MeService>();
        services.AddScoped<IMeService>(sp => sp.GetRequiredService<MeService>());
        services.AddScoped<ITeamPortal>(sp => sp.GetRequiredService<MeService>());
        services.AddScoped<ITeamDay, TeamDayService>(); // S1.69a: the manager's day view
        services.AddScoped<IMeSearch, MeSearchService>(); // S1.71a: the phone's global search (MUX-11)
        services.AddScoped<IAttachmentOwner, PersonPhotoAttachmentOwner>(); // S1.68c: the profile photo's file

        // S1.26b: the workspaces. A module adds a source by registering an IWorkspaceSource here or next to its own services.
        services.AddScoped<WorkspaceReader>();
        services.AddScoped<IWorkspaceSource, ServiceRequestSource>();
        services.AddScoped<IWorkspaceSource, ChangeRequestSource>();
        services.AddScoped<IWorkspaceSource, LeaveRequestSource>(); // S1.69b
        services.AddScoped<IWorkspaceSource, AttendanceExceptionSource>(); // S1.69b
        services.AddScoped<IWorkspaceSource, LocationNoticeSource>(); // X1 (FR-HRM-PRV-06)
        services.AddScoped<IWorkspaceSource, HelpdeskSource>(); // S1.72c instalment 2 (WSP-17)
        services.AddScoped<IWorkspaceSource, DocumentSource>();
        services.AddScoped<IWorkspaceSource, ContractEndSource>();
        services.AddScoped<IWorkspaceSource, ProbationSource>();
        services.AddScoped<IWorkspaceSource, PayPeriodSource>();
        services.AddScoped<IWorkspaceSource, PayRunSource>();
        services.AddScoped<IWorkspaceSource, FailedPaymentSource>();
        services.AddScoped<IWorkspaceSource, ComplianceSource>();
        services.AddScoped<IWorkspaceSource, TrainingSource>(); // S1.50b overdue required training
        services.AddScoped<IWorkspaceService, WorkspaceService>();
        services.AddScoped<IWorkforceTiles, WorkforceTiles>(); // S1.69b
        return services;
    }

    /// <summary>The approval end of change requests (both hosts: decided in the API host, escalated in the worker).</summary>
    public static IServiceCollection AddHrmSelfServiceOutcome(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWorkflowOutcomeHandler, ChangeRequestHandler>();

        // G14: files of a change and of a request, in both hosts (the privacy purge in the worker asks every owner).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, ChangeRequestFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, ServiceRequestFileOwner>());
        return services;
    }
}
