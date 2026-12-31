using Erp.Hrm.Application.Employments;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Infrastructure.Forms;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Registers the employment services of slice S1.20b. Both hosts get the document type <c>hrm.employment_event</c> with its outcome
/// handler (escalation runs in the worker), the approver directory (line managers, ruling Q7), the employee counters (the limit at
/// hire, the monthly meter; S1.09b ruling Q8) and the HR job manifest; the worker also gets the job's handler.
/// </summary>
public static class EmploymentServices
{
    /// <summary>The HR module's workflow manifest (embedded <c>Access/workflow.json</c>).</summary>
    public static string WorkflowManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.workflow.json");

    /// <summary>The HR module's notification catalogue (embedded <c>Access/notification-events.json</c>, S1.20c); each host registers it.</summary>
    public static string NotificationManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.notification-events.json");

    /// <summary>The HR module's job manifest (embedded <c>Access/jobs.json</c>).</summary>
    public static string JobManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.jobs.json");

    /// <summary>
    /// What both hosts need. The API host adds <see cref="AddHrmEmploymentApi"/>, the worker <see cref="AddHrmEmploymentWorker"/>; each
    /// host registers <see cref="WorkflowManifest"/> as a workflow document-type source (the manifest reader is the kernel's).
    /// </summary>
    public static IServiceCollection AddHrmEmployment(this IServiceCollection services)
    {
        services.AddHrmPolicyCore(); // S1.23a: the applier opens probations through the policy resolver
        services.AddScoped<EmploymentApplier>();
        services.AddScoped<EmploymentChangeCheck>();
        services.AddScoped<IWorkflowOutcomeHandler, EmploymentEventHandler>();
        services.AddScoped<IApproverDirectory, HrmApproverDirectory>();
        services.AddScoped<IPersonAccounts, HrmPersonAccounts>(); // X4: one person, whatever the account or employment (R-3890)
        Letters.LetterServices.AddHrmLettersOutcome(services); // S1.24b letter approval end
        SelfService.SelfServiceServices.AddHrmSelfServiceOutcome(services); // S1.26a change request approval end
        services.AddSingleton(new Erp.Kernel.Contracts.Settings.SettingCeiling(Erp.Hrm.Contracts.Generated.HrmSettingKeys.HrmSepLeaverAccessDays)); // G24: more days for leavers only by two people
        Separations.SeparationServices.AddHrmSeparationsOutcome(services); // S1.25b separation and probation sign-off ends
        Expenses.ExpenseServices.AddHrmExpenses(services); // S1.42 expense claims: approval end, receipt files, payroll input, payment return
        Learning.LearningServices.AddHrmLearning(services); // S1.50a enrolment approval end and learning files
        Performance.PerformanceServices.AddHrmPerformance(services); // S1.49a goal approval end and goal evidence files
        Privacy.PrivacyServices.AddHrmPrivacy(services); // S1.53a personal data source, planner and privacy approval ends
        services.AddSingleton<ILimitCounter, ActiveEmployeeLimitCounter>();
        services.AddSingleton<IActiveEmployeeCounter, ActiveEmployeeCounter>();
        services.AddSingleton(new JobManifestSource(JobManifest));
        return services;
    }

    /// <summary>The employment services of the API host.</summary>
    public static IServiceCollection AddHrmEmploymentApi(this IServiceCollection services)
    {
        services.AddScoped<EmploymentService>();
        services.TryAddScoped<BatchApproval>(); // review S1.73a M1: an approved batch's approval stands for each person's (R-1350)
        services.AddScoped<IEmploymentService>(sp => sp.GetRequiredService<EmploymentService>());
        services.AddScoped<IEmploymentMoves>(sp => sp.GetRequiredService<EmploymentService>());
        services.AddScoped<IEmploymentTermsService, EmploymentTermsService>();
        services.AddScoped<IEmployeeBankAccountService, EmployeeBankAccountService>(); // S1.20d payment accounts
        services.AddScoped<IStatutoryRegistrationService, StatutoryRegistrationService>();
        services.AddScoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, PrimaryChangeHandler>(); // S1.73a: approval of a change of the main employment
        services.AddScoped<IEmploymentPrimaryService, EmploymentPrimaryService>();
        services.AddScoped<IBulkUpdateService, BulkUpdates.BulkUpdateService>(); // S1.73a bulk update of employees' job details
        services.AddScoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, BulkUpdates.BulkUpdateHandler>();
        services.AddScoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, BulkUpdates.BulkUpdateRollbackHandler>(); // review S1.73a M2: the rollback's own approval
        services.AddScoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, BankAccountChangeHandler>(); // approval of held account changes
        services.AddScoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, OwnBankAccountRequestHandler>(); // G4: approval of the employee's own request
        services.AddHrmPayrollApi(); // S1.34a pay groups, calendar and readiness
        services.AddHrmForms(); // S1.48 form designer and responses
        Leave.LeaveServices.AddHrmLeaveApi(services); // S1.32a leave types, ledger, balances and recompute
        Expenses.ExpenseServices.AddHrmExpensesApi(services); // S1.42 expense claim service
        Learning.LearningServices.AddHrmLearningApi(services); // S1.50a learning service
        Performance.PerformanceServices.AddHrmPerformanceApi(services); // S1.49a performance service
        Privacy.PrivacyServices.AddHrmPrivacyApi(services); // S1.53a privacy requests and exports
        return services;
    }

    /// <summary>The daily jobs of the worker host (ruling Q12; S1.20c contract and probation reminders).</summary>
    /// <summary>The worker host's part (S1.73a): the ends of the bulk update and rollback approvals, which the startup check of the workflow registry asks every host for.</summary>
    public static IServiceCollection AddHrmBulkUpdatesWorker(this IServiceCollection services)
    {
        services.AddScoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, BulkUpdates.BulkUpdateHandler>();
        services.AddScoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, BulkUpdates.BulkUpdateRollbackHandler>(); // review S1.73a M2: the rollback's own approval
        return services;
    }

    public static IServiceCollection AddHrmEmploymentWorker(this IServiceCollection services)
    {
        services.AddSingleton<IJobHandler, EmploymentEventsDueJob>();
        services.AddSingleton<IJobHandler, EmploymentTermsDueJob>();
        services.AddHrmPayrollWorker(); // S1.34a cut-off reminders
        Leave.LeaveServices.AddHrmLeaveWorker(services); // S1.32a leave accrual and recompute jobs
        Privacy.PrivacyServices.AddHrmPrivacyWorker(services); // S1.53a retention purge job
        // R-576 (found by the S1.53b install test): the worker checks at start that every approval route it escalates has its end; the ends of form
        // responses (S1.48), increment proposals (S1.44a) and loan applications (S1.41) were registered in the API host only, so the worker refused to start.
        services.AddHrmForms();
        services.AddHrmLoans();
        Compensation.CompensationServices.AddHrmCompensation(services);
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(EmploymentServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
