using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Privacy;
using Erp.Hrm.Infrastructure.Relations;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>Registration of work-time trails (slice S1.81b, CR-199 Part B).</summary>
public static class TrailServices
{
    /// <summary>What the phone's punch needs (R-1937): called by the location registration, wherever a punch can be taken.</summary>
    internal static IServiceCollection AddHrmTrailSessions(this IServiceCollection services)
    {
        services.TryAddScoped<TrailGate>();
        services.TryAddScoped<TrailSessions>();
        return services;
    }

    /// <summary>
    /// Both hosts: the services, the guards of the switch and of the legal review with the right that lets HR record it and switch trails off (R-1935), the ends of the two held changes, the
    /// export reader (the worker makes the file) and the consumer of the phone's events.
    /// </summary>
    public static IServiceCollection AddHrmTrails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmTrailSessions();
        services.AddSingleton<Erp.Kernel.Contracts.Metadata.IDependencySource, TrailDependencies>(); // S1.74d2 (FR-ADM-NAV-06)
        services.TryAddScoped<CaseCalendar>();
        services.TryAddScoped<PrivacyPlanner>();
        services.TryAddScoped<ITrailPolicyService, TrailPolicyService>();
        services.TryAddScoped<ITrailAssignmentService, TrailAssignmentService>();
        services.TryAddScoped<ITrailNoticeService, TrailNoticeService>();
        services.TryAddScoped<ITrailIngestion, TrailIngestion>();
        services.TryAddScoped<TrailViews>();
        services.TryAddScoped<ITrailViews>(sp => sp.GetRequiredService<TrailViews>());
        foreach (var key in new[] { HrmSettingKeys.HrmTrailEnabled, HrmSettingKeys.HrmTrailLegalReviewBy, HrmSettingKeys.HrmTrailLegalReviewOn })
        {
            services.AddScoped<ISettingChangeGuard>(sp => new TrailSwitch(key, sp.GetRequiredService<TrailGate>(), sp.GetRequiredService<AttendanceSettingReader>(), sp.GetRequiredService<IClock>()));
            services.AddSingleton(new SettingDelegation(key, TrailPermissions.Configure));
        }

        services.AddSingleton(new SettingWithdrawal(HrmSettingKeys.HrmTrailEnabled)); // R-1947
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHeldChangeHandler, TrailPolicyChangeHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHeldChangeHandler, TrailAssignmentChangeHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IExportRowReader, TrailDayExportReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, TrailDeviceEndsConsumer>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, TrailCoverEndsConsumer>()); // R-3336
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmTrails"/> and the jobs <c>hrm.trail_sessions_close</c> and <c>hrm.trail_purge</c>.</summary>
    public static IServiceCollection AddHrmTrailsWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmTrails();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TrailSessionsCloseJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TrailPurgeJob>());
        return services;
    }
}
