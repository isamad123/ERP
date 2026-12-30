using Erp.Hrm.Application.Leave;
using Erp.Hrm.Infrastructure.Access;
using Erp.Kernel.Contracts.Attendance;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// Registers the leave engine of slice S1.32 (called from the HR employment registration of each host): the readers, the entitlement planner
/// and the recompute, the approval outcome handlers, the payroll feeds and the file owner of requests for both hosts; the leave type, ledger,
/// recompute, request, year-end and transfer services, the held year-end handler and the pack leave types for the API host; the accrual,
/// recompute, year-end and expiry jobs and the comp-off and transfer consumers for the worker. <see cref="IAttendancePeriodLock"/> is S1.31's lock (added once).
/// </summary>
public static class LeaveServices
{
    public static IServiceCollection AddHrmLeave(this IServiceCollection services)
    {
        Attendance.AttendanceServices.AddAttendancePeriodLock(services); // S1.31's lock (FR-XM-26)
        services.AddScoped<LeavePolicyReader>();
        services.AddScoped<LeaveYearSetting>();
        services.AddScoped<LeaveYearsInForce>(); // R-3221: "this leave year" of the reports, the dashboard and the executive figure
        services.AddScoped<WorkedTimeReader>();
        services.AddScoped<EntitlementPlanner>();
        services.AddScoped<LeaveRecompute>();

        // S1.32b: approvals of requests and cancellations (decided in the API host, escalated in the worker), payroll feeds, files of requests.
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, LeaveRequestHandler>();
        services.AddScoped<Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, LeaveCancellationHandler>();
        services.AddScoped<Contracts.Leave.ILeaveDeductions, LeaveDeductionReader>();
        services.AddScoped<Contracts.Leave.ILeaveEncashments, LeaveEncashmentReader>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, LeaveRequestAttachmentOwner>();

        // S1.33b: the standard leave reports, and each of them as an exportable list for the export engine (both hosts: the worker makes the file).
        services.AddScoped<IOwnRecord, OwnLeaveRequest>(); // R-3251
        services.TryAddTransient<Erp.Hrm.Infrastructure.Reports.NamedRows>();
        services.AddScoped<ILeaveReportService, Reports.LeaveReportService>();
        services.AddScoped<ILeaveLiabilityService, Reports.LeaveLiabilityService>();
        foreach (var code in Contracts.Leave.LeaveReportCodes.All)
        {
            services.AddPlainExport(sp => new Reports.LeaveReportExportReader(sp, code), LeaveNames.Requests, LeaveNames.Days, LeaveNames.Ledger); // R-3202
        }

        return services;
    }

    public static IServiceCollection AddHrmLeaveApi(this IServiceCollection services)
    {
        services.AddHrmLeave();
        services.AddScoped<ILeaveTypeService, LeaveTypeService>();
        services.AddScoped<ILeaveLedgerService, LeaveLedgerService>();
        services.AddScoped<ILeaveRecomputeService, LeaveRecomputeService>();
        services.AddScoped<Kernel.Contracts.Settings.ISettingChangeGuard, LeaveYearStartGuard>(); // review S1.32a finding 3
        services.AddScoped<LeaveRestrictionChecker>(); // S1.73b: blackout periods and team maximum (LVE-09)
        services.AddScoped<LeaveRequestPlanner>(); // S1.32b requests, year-end, transfers, pack leave types
        services.AddScoped<ILeaveRequestService, LeaveRequestService>();
        services.AddScoped<ILeaveCalendarService, LeaveCalendarService>(); // S1.33a
        services.AddScoped<IMyLeaveService, MyLeaveService>(); // S1.68b
        services.AddScoped<ILeaveYearEndService, LeaveYearEndService>();
        services.AddScoped<ILeaveRunService, LeaveRunService>(); // CR-230: the leave jobs HR starts for a company
        services.AddScoped<ILeaveTransferService, LeaveTransferService>();
        services.AddScoped<Kernel.Contracts.Access.IHeldChangeHandler, YearEndConfirmHandler>();
        services.AddSingleton<Kernel.Contracts.Packs.IPackObjectHandler, LeaveTypePackHandler>();
        return services;
    }

    public static IServiceCollection AddHrmLeaveWorker(this IServiceCollection services)
    {
        services.AddHrmLeave();
        services.AddSingleton<IJobHandler, LeaveAccrualJob>();
        services.AddSingleton<IJobHandler, LeaveRecomputeJob>();
        services.AddSingleton<IJobHandler, LeaveYearEndJob>(); // S1.32b
        services.AddSingleton<IJobHandler, LeaveExpiryJob>();
        services.AddScoped<IEventConsumer, CompOffConsumer>();
        services.AddScoped<IEventConsumer, LeaveTransferConsumer>();
        return services;
    }
}
