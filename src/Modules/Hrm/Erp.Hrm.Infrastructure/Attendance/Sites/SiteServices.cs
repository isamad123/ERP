using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Attendance.Sites;

/// <summary>Registration of attendance sites and geo-fences (slice S1.64a).</summary>
public static class SiteServices
{
    /// <summary>
    /// Both hosts: the services, the resolver contract <see cref="IAttendanceSites"/> (part b's capture and S1.67's field duty ask it), the two import writers (the worker runs
    /// imports), the export reader (the worker runs exports) and the end of the temporary-site approval (the worker decides on escalation, S1.53b R-576).
    /// </summary>
    public static IServiceCollection AddHrmSites(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<SiteResolver>();
        services.TryAddScoped<IAttendanceSites>(sp => sp.GetRequiredService<SiteResolver>());
        services.TryAddScoped<ISiteService, SiteService>();
        services.TryAddScoped<IFenceService, FenceService>();
        services.TryAddScoped<ISiteApplicabilityService, SiteApplicabilityService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModuleImportWriter, SiteImportWriter>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModuleImportWriter, SiteApplicabilityImportWriter>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IExportRowReader, SiteExportReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, TemporarySiteHandler>());
        Location.LocationServices.AddHrmLocation(services); // S1.64b: capture with location, evidence, notices, exceptions and their review, the simulator
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmSites"/>, the expiry job <c>hrm.site_expiry</c> the evidence purge <c>hrm.location_evidence_purge</c> (S1.64c) and the day record <c>hrm.field_journey_days</c> (S1.81a).</summary>
    public static IServiceCollection AddHrmSitesWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmSites();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, SiteExpiryJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Location.LocationEvidencePurgeJob>()); // S1.64c (R-972)
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, Location.Journeys.FieldJourneyDaysJob>()); // S1.81a (R-1993)
        return services;
    }
}
