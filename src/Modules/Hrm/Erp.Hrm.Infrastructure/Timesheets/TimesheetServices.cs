using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Timesheets;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>Registers the project timesheets of slice S1.90 (called from the attendance registration of each host).</summary>
public static class TimesheetServices
{
    /// <summary>Both hosts: the end of an approval (the worker decides on escalation) and the reports with their export readers (the worker makes the files).</summary>
    public static IServiceCollection AddHrmTimesheets(this IServiceCollection services)
    {
        services.TryAddScoped<TimesheetData>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, TimesheetHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRecordValueGate, TimesheetHistoryGate>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRecordValueGate, TimesheetEntryHistoryGate>());
        services.TryAddScoped<ITimesheetReportService, TimesheetReportService>();
        foreach (var code in TimesheetReportCodes.All)
        {
            services.AddScoped<IExportRowReader>(sp => new TimesheetReportExportReader(sp, code));
        }

        return services;
    }

    public static IServiceCollection AddHrmTimesheetsApi(this IServiceCollection services)
    {
        services.TryAddScoped<IMyTimesheets, MyTimesheets>();
        services.TryAddScoped<ITimesheetService, TimesheetService>();
        return services;
    }
}
