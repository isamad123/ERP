using Erp.Hrm.Application.Attendance;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>Registration of location capture, evidence, notices, exceptions and the simulator (slice S1.64b).</summary>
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
        services.TryAddScoped<IAttendanceLocationCapture, LocationCaptureService>();
        services.TryAddScoped<ILocationNoticeService, LocationNoticeService>();
        services.TryAddScoped<ILocationExceptionService, LocationExceptionService>();
        services.TryAddScoped<ILocationSimulator, LocationSimulator>();
        services.TryAddScoped<IFieldDutyAssignments, NoFieldDutyAssignments>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, LocationExceptionHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, LocationExceptionAttachmentOwner>());
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(LocationServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
