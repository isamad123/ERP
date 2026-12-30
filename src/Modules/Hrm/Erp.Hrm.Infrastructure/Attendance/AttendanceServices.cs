using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Infrastructure.Devices;
using Erp.Hrm.Infrastructure.Reports;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Attendance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Attendance;

/// <summary>Registers the attendance capture services of slice S1.27a. The API host adds the capture service, the worker host the purge job.</summary>
public static class AttendanceServices
{
    /// <summary>What both hosts need: the event store (later also used by the device connectors) and its settings reader.</summary>
    public static IServiceCollection AddHrmAttendance(this IServiceCollection services)
    {
        services.AddScoped<AttendanceSettingReader>();
        services.AddScoped<IAttendanceEventStore, AttendanceEventStore>();
        services.AddSingleton<IAttendanceDeviceDriver, GenericPushDriver>(); // S1.27b device drivers (the extension point of ATT-03)
        services.AddSingleton<IAttendanceDeviceDriver, ZkTecoDriver>();
        services.AddScoped<DeviceRuntime>();
        services.AddScoped<DeviceIngestion>();
        services.AddScoped<Kernel.Contracts.Itg.IConnectorProvider, DeviceConnector>(); // S1.74d (FR-ADM-INT-03)

        // S1.29a attendance engine: approved leave and duty by day (S1.32b and S1.30 write the requests), re-queueing, the processor.
        services.AddAttendancePeriodLock(); // S1.31: the real lock replaces the reading implementation of S1.32a
        services.TryAddScoped<IApprovedLeaveDays, ApprovedLeaveDaysReader>();
        services.TryAddScoped<IApprovedDutyDays, ApprovedDutyDaysReader>();
        services.TryAddScoped<IAttendanceReprocessing, AttendanceReprocessing>();
        services.AddScoped<EffectiveShiftReader>(); // S1.28b's effective shift is the engine's day plan (R-158); needs IHolidayCalendars from the host
        services.AddScoped<IEffectiveShiftReader>(sp => sp.GetRequiredService<EffectiveShiftReader>());
        services.AddScoped<AttendanceConsequences>(); // S1.29b: overtime entries and lateness penalties follow the results
        services.AddScoped<AttendanceDayProcessor>();
        services.TryAddScoped<IOvertimeInputs, OvertimeInputReader>(); // S1.29b payroll hand-off (S1.35 reads both)
        services.TryAddScoped<ILatenessDeductions, LatenessDeductionReader>();

        // S1.30b: the standard attendance reports, and each of them as an exportable list for the export engine (both hosts: the worker makes the file).
        services.AddScoped<IAttendanceReportService, Reports.AttendanceReportService>();
        foreach (var code in AttendanceReportCodes.All)
        {
            services.AddScoped<Kernel.Contracts.Itg.IExportRowReader>(sp => new Reports.AttendanceReportExportReader(sp, code));
        }

        services.AddHrmReports(); // S1.51a: the standard HR reports and their export readers (both hosts)

        // S1.30a: the end of an approval of a regularization or duty request (an approval can be decided through either host).
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, RegularizationHandler>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, DutyRequestHandler>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, OvertimeHandler>(); // S1.29b overtime and waivers
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, PenaltyWaiverHandler>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, RegularizationAttachmentOwner>(); // S1.30b proof files (R-161, CR-114)
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, DutyRequestAttachmentOwner>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, PeriodLockHandler>(); // S1.31 lock, reopen and adjustment approvals
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, PeriodReopenHandler>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, AttendanceAdjustmentHandler>();
        services.TryAddScoped<IAttendanceAdjustments, AttendanceAdjustmentReader>(); // S1.31 payroll hand-off (S1.35, S1.39 read it)
        Timesheets.TimesheetServices.AddHrmTimesheets(services); // S1.90 project timesheets: approval end, reports and their export readers
        return services;
    }

    /// <summary>
    /// The attendance period lock of slice S1.31 (FR-XM-26): <see cref="IAttendancePeriodLock"/> and the payroll runs it asks (<see cref="IPayRunStates"/>, replaced by the
    /// run service of S1.35/S1.38). Called by every registration that needs the lock (attendance and leave), added once.
    /// </summary>
    public static IServiceCollection AddAttendancePeriodLock(this IServiceCollection services)
    {
        services.TryAddScoped<AttendancePeriodLocks>();
        services.TryAddScoped<AttendanceClosings>(); // G24 (R-3859)
        services.TryAddScoped<IAttendancePeriodLock>(sp => sp.GetRequiredService<AttendancePeriodLocks>());
        services.TryAddScoped<IPayRunStates, PayRunTableStates>();
        return services;
    }

    /// <summary>The attendance endpoints' services (API host).</summary>
    public static IServiceCollection AddHrmAttendanceApi(this IServiceCollection services)
    {
        services.AddScoped<KioskGuard>(); // X1: wrong numbers per shared screen
        services.AddScoped<KioskPins>(); // G21: a person's PIN at the shared screen
        services.AddScoped<IKioskPinService, KioskPinService>();
        services.AddScoped<IAttendanceCaptureService, AttendanceCaptureService>();
        services.AddScoped<IDeviceService, DeviceService>(); // S1.27b
        services.AddScoped<IDeviceMappingService, DeviceMappingService>();
        services.AddScoped<IDevicePushService, DevicePushService>();
        services.AddScoped<IAttendanceDayService, AttendanceDayService>(); // S1.29a
        services.AddScoped<IAttendanceRequestService, AttendanceRequestService>(); // S1.30a
        services.AddScoped<IMyAttendanceService, MyAttendanceService>(); // S1.68a: the person's own month and day for the phone
        services.AddScoped<IAttendanceConsequenceService, AttendanceConsequenceService>(); // S1.29b
        services.AddScoped<Reports.AttendanceDashboardService>();
        services.AddScoped<IAttendanceDashboardService>(sp => sp.GetRequiredService<Reports.AttendanceDashboardService>()); // S1.30b live dashboard (the reports are registered for both hosts above)
        services.AddScoped<Reports.ITeamDayClassifier>(sp => sp.GetRequiredService<Reports.AttendanceDashboardService>()); // S1.69a: the team page uses the dashboard's classification
        services.AddScoped<IAttendanceLockService, AttendanceLockService>(); // S1.31 lock console and adjustments
        services.AddScoped<IAttendanceAdjustmentService, AttendanceAdjustmentService>();
        Timesheets.TimesheetServices.AddHrmTimesheetsApi(services); // S1.90 the own weeks, sent weeks and who may book
        return services;
    }

    /// <summary>The shift and roster services (slice S1.28a), for the API host: shifts, rosters and the shift policy reader.</summary>
    public static IServiceCollection AddHrmRostering(this IServiceCollection services)
    {
        services.AddScoped<ShiftPolicyReader>();
        services.AddScoped<IShiftService, ShiftService>();
        services.AddScoped<IRosterService, RosterService>();
        services.AddScoped<IHolidayService, HolidayService>(); // S1.28b: Hijri dates and optional holidays
        services.AddScoped<EffectiveShiftService>();
        services.AddScoped<IEffectiveShiftService>(sp => sp.GetRequiredService<EffectiveShiftService>());
        return services;
    }

    /// <summary>The attendance jobs and consumers of the worker host.</summary>
    public static IServiceCollection AddHrmAttendanceWorker(this IServiceCollection services)
    {
        services.AddHrmAttendance(); // the event store and the device drivers the sync job uses
        services.AddSingleton<IJobHandler, AttendancePurgeJob>();
        services.TryAddSingleton<Erp.BuildingBlocks.Infrastructure.Resilience.ConnectorBreakers>(); // S1.53b: one breaker per device (NFR-16)
        services.AddSingleton<IJobHandler, DeviceSyncJob>(); // S1.27b
        services.AddScoped<IEventConsumer, DeviceSeparationConsumer>();
        services.AddSingleton<IJobHandler, AttendanceProcessJob>(); // S1.29a nightly and on-demand processing
        services.AddSingleton<IJobHandler, PunchReminderJob>(); // part G12 (R-3649): same-day check-in and check-out reminders
        services.AddScoped<IEventConsumer, AttendanceReprocessConsumer>(); // S1.29a re-queued days
        return services;
    }
}
