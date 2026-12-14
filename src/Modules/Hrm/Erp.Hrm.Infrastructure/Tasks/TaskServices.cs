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
        services.TryAddScoped<TaskLocationCapture>();
        services.TryAddScoped<ITaskService, TaskService>();
        services.TryAddScoped<IFieldDutyService, FieldDutyService>();
        services.Replace(ServiceDescriptor.Scoped<IFieldDutyAssignments, FieldDutyAssignments>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, TaskReviewHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, TaskFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, TaskSeparationConsumer>());
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmTasks"/> and the job <c>hrm.task_auto_close</c>.</summary>
    public static IServiceCollection AddHrmTasksWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmTasks();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, TaskAutoCloseJob>());
        return services;
    }
}
