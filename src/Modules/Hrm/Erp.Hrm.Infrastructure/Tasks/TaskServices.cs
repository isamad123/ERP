using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Tasks;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>Registration of field tasks (slice S1.67a).</summary>
public static class TaskServices
{
    /// <summary>
    /// Both hosts: the setup, task and field-duty services, the task-event location capture, the real field-duty contract of attendance mode D (replacing S1.64b's
    /// "none"), the end of a task's review (the worker decides on escalation, S1.53b R-576), the owner of a task's files and the separation consumer.
    /// </summary>
    public static IServiceCollection AddHrmTasks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ITaskSetupService, TaskSetupService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Erp.Kernel.Contracts.Metadata.IStatusModelSource, TaskStatusModelSource>());
        services.TryAddScoped<TaskLocationCapture>();
        services.TryAddScoped<ITaskService, TaskService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Itg.IModuleImportWriter, TaskImportWriter>()); // S1.67b, TFA-12
        services.TryAddScoped<ITaskInsight>(sp => (TaskService)sp.GetRequiredService<ITaskService>());
        services.TryAddScoped<IFieldDutyService, FieldDutyService>();
        services.TryAddScoped<ITaskReportService, Reports.TaskReportService>(); // S1.67b item 14
        services.TryAddScoped<ITaskRecurrenceService, TaskRecurrenceService>(); // G11, FR-HRM-TFA-08
        foreach (var code in TaskReportCodes.All)
        {
            services.AddScoped<Erp.Kernel.Contracts.Itg.IExportRowReader>(sp => new Reports.TaskReportExportReader(sp, code));
        }
        services.Replace(ServiceDescriptor.Scoped<IFieldDutyAssignments, FieldDutyAssignments>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, TaskReviewHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, TaskFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, TaskSeparationConsumer>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, TaskNoticeConsumer>());
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmTasks"/> and the jobs <c>hrm.task_auto_close</c>, <c>hrm.task_reminders</c> and <c>hrm.task_evidence_purge</c> (S1.67b).</summary>
    public static IServiceCollection AddHrmTasksWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmTasks();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskAutoCloseJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskReminderJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskEvidencePurgeJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskRecurrenceJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskRecurrenceRunJob>());
        return services;
    }
}
