using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Separations;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>Registration of separations and the probation outcome (slice S1.25b).</summary>
public static class SeparationServices
{
    /// <summary>The separation and probation services, the clearance contract with its open-item sources and the held withdrawal (the API host).</summary>
    public static IServiceCollection AddHrmSeparations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<SeparationLifecycle>();
        services.AddScoped<SeparationStarter>();
        services.AddScoped<ISeparationService, SeparationService>();
        services.AddScoped<IMyExitService, MyExitService>(); // S1.71c: the leaver's own exit on the phone
        services.AddScoped<IProbationReviewService, ProbationReviewService>();
        services.AddScoped<ISeparationClearance, SeparationClearance>();
        services.AddScoped<ISeparationOpenItemSource, LoanOpenItemSource>();
        services.AddScoped<ISeparationOpenItemSource, ExpenseOpenItemSource>();
        services.AddScoped<ISeparationOpenItemSource, Compensation.BenefitClaimOpenItemSource>(); // G8, FR-XM-29: benefit claims not decided or not yet paid
        services.AddScoped<ISeparationOpenItemSource, Payroll.EarlySalary.EarlySalaryOpenItemSource>(); // S1.82a (R-2106): early payments not balanced yet
        services.AddScoped<ISeparationOpenItemSource, TravelAdvanceOpenItemSource>(); // S1.75d, FR-XM-29: a travel advance neither used nor returned
        services.AddScoped<ISeparationOpenItemSource, AssetOpenItemSource>(); // S1.43 unreturned assets recorded on the settlement (ruling Q4)
        services.AddScoped<ISeparationOpenItemSource, TaskOpenItemSource>(); // S1.43 review finding 11: the leaver's tasks on other checklists
        services.AddScoped<ISeparationOpenItemSource, FieldTaskOpenItemSource>(); // G6 (R-3288): field tasks nobody else works on
        services.AddScoped<ISeparationOpenItemSource, ComplianceOpenItemSource>(); // S1.43 review finding 11: the leaver's compliance tasks
        services.AddScoped<IHeldChangeHandler, SeparationReverseHandler>();
        return services;
    }

    /// <summary>The approval ends of separations and probation sign-offs (both hosts: decided in the API host, escalated in the worker).</summary>
    public static IServiceCollection AddHrmSeparationsOutcome(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWorkflowOutcomeHandler, SeparationWorkflowHandler>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRecordValueGate, SeparationHistoryGate>()); // both hosts: the change log's export runs in the worker (R-1750)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRecordValueGate, ProbationHistoryGate>()); // G30
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRecordValueGate, ProbationFormHistoryGate>());
        services.AddScoped<IWorkflowOutcomeHandler, ProbationReviewHandler>();
        return services;
    }

    /// <summary>The daily job that completes separations on their last working day (the worker host).</summary>
    public static IServiceCollection AddHrmSeparationsWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IJobHandler, SeparationCompletionJob>();
        return services;
    }
}
