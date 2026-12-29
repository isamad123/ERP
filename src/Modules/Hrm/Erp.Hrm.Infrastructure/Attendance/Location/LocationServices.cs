using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>Registration of location capture, evidence, notices, exceptions and the simulator (slice S1.64b), and the map, evidence views, purpose register and export (S1.64c).</summary>
public static class LocationServices
{
    /// <summary>HR's mobile command manifest (<c>Access/mobile-commands.json</c>): the hosts hand it to the kernel's sync machinery (<c>AddMobileManifest("hrm", …)</c>).</summary>
    public static string MobileManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.mobile-commands.json");

    /// <summary>
    /// Both hosts (called by the sites registration): the capture, notice, exception and simulator services, the field-duty contract's answer until S1.67, the end of a
    /// location exception's review (the worker decides on escalation, S1.53b R-576) and the owner of its proof files.
    /// </summary>
    public static IServiceCollection AddHrmLocation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<AttendanceSettingReader>();
        Trails.TrailServices.AddHrmTrailSessions(services); // S1.81b: a check-in on the person's own phone may start a trail
        services.TryAddScoped<IAttendanceLocationCapture, LocationCaptureService>();
        services.TryAddScoped<LocationNoticeAges>(); // X1: whether the notice in force still says what is done
        services.TryAddScoped<ILocationNoticeService, LocationNoticeService>();
        services.TryAddScoped<ILocationExceptionService, LocationExceptionService>();
        services.TryAddScoped<ILocationSimulator, LocationSimulator>();
        services.TryAddScoped<IFieldDutyAssignments, NoFieldDutyAssignments>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, LocationExceptionHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, LocationExceptionAttachmentOwner>());

        // S1.64c: the map, the evidence of one punch and the acceptable use; the purpose register and its DPIA document; the export of the map's points.
        services.TryAddScoped<LocationMapService>();
        services.TryAddScoped<ILocationMapService>(sp => sp.GetRequiredService<LocationMapService>());
        services.TryAddScoped<LocationDpiaData>();
        services.AddScoped<ITemplateDataProvider>(sp => sp.GetRequiredService<LocationDpiaData>());
        services.TryAddScoped<ILocationPurposeService, LocationPurposeService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IExportRowReader, LocationPointsExportReader>());

        // S1.81a (CR-199 Part A): field journey assignments, their approval by a second person, and the journeys of stops.
        services.TryAddScoped<IFieldJourneyAssignmentService, Journeys.FieldJourneyAssignmentService>();
        services.TryAddScoped<IFieldJourneyService, Journeys.FieldJourneyService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHeldChangeHandler, Journeys.FieldJourneyChangeHandler>());
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(LocationServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
