using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// Registers the payroll engine of slice S1.35a: the snapshot builder, the input providers of this slice with their named inputs, the run and input
/// services. Later providers (S1.41 loans, S1.42 expenses) and statutory calculators (S1.36 tax, S1.37 contributions) add theirs next to these in the
/// registrations both hosts call (the worker host calls <see cref="AddHrmPayrollEngineWorker"/> for the chunked job, S1.35b).
/// </summary>
public static class PayEngineServices
{
    public static IServiceCollection AddHrmPayrollEngine(this IServiceCollection services)
    {
        services.TryAddScoped<PaySnapshotBuilder>();
        services.TryAddScoped<PayCalculator>(); // S1.35b: the chunk and the finish of the job hrm.payroll_calculate
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, AttendanceLeaveInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, OvertimeInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, AbsenceInputProvider>()); // S1.54b G1: absent days the attendance policy makes unpaid
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, LatenessInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, AdjustmentInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, PayInputRowsProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, LoanInputProvider>()); // S1.41: due loan installments become deductions (any host that calculates a run)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, Compensation.BenefitPremiumInputProvider>()); // S1.44a: benefit premiums become deductions (regular runs)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, Compensation.BenefitClaimInputProvider>()); // G8: approved benefit claims the company pays
        services.TryAddScoped<ILoanRecoveryPosting, LoanRecoveryPosting>(); // S1.41: the ledger entries when a run locks
        services.TryAddScoped<Erp.Hrm.Contracts.Compensation.IProvidentFundPosting, Compensation.ProvidentFundPosting>(); // S1.44b: the provident fund's entries when a run locks
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IStatutoryCalculator, TaxCalculator>()); // S1.36a: income tax of components flagged income_tax (rules from the tax_rule policy)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IStatutoryCalculator, ContributionCalculator>()); // S1.37a: contribution shares of components flagged contribution (schemes from the contribution_scheme policies)
        services.AddSingleton(AttendanceLeaveInputProvider.Names);
        services.AddSingleton(OvertimeInputProvider.Names);
        services.AddSingleton(AbsenceInputProvider.Names);
        services.AddSingleton(LatenessInputProvider.Names);
        services.AddSingleton(AdjustmentInputProvider.Names);
        services.TryAddScoped<IPayRunService, PayRunService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Audit.IExceptionDescriber, Exceptions.PayExceptionDescriber>()); // G7 (R-3766): payroll's words in the exception report (the page and its file)
        // S1.39b: off-cycle runs (the S1.43 hook), approved advances into an advance run.
        services.TryAddScoped<OffCycle.OffCycleRunCreator>();
        services.TryAddScoped<IOffCycleRuns>(sp => sp.GetRequiredService<OffCycle.OffCycleRunCreator>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, OffCycle.AdvanceInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, OffCycle.HeldReleaseInputProvider>()); // S1.62b: held salaries of a held_release run
        // S1.34b names and cycles; S1.35a the grammar and the named inputs of every registered provider (R-282). In both hosts since S1.86: the worker imports pay inputs, whose service asks for it.
        services.TryAddSingleton<IFormulaValidator>(sp => new FormulaValidator(sp.GetServices<PayInputNameSet>()));
        // S1.82a (CR-201): early salary runs, the balances a period-paying run takes off, and a leaver's open item.
        services.TryAddScoped<EarlySalary.EarlySalaryRuns>();
        services.TryAddScoped<IEarlySalaryService, EarlySalary.EarlySalaryService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, EarlySalary.EarlyReleaseInputProvider>());
        services.TryAddScoped<IPayInputService, PayInputService>();
        // R-3415: one-time inputs and cancellations that wait for a payroll manager. In both hosts: the worker imports files, whose rows wait too.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, PayInputsHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, PayInputCancelHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Itg.IModuleImportWriter, PayInputImportWriter>()); // S1.86: one-time inputs from a file (FR-HRM-PAY-07)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Itg.IModuleImportRowAccess, PayInputImportAccess>()); // and who reads its rows again (review S1.86 M2)
        services.TryAddScoped<IContributionLines, Contributions.ContributionLines>(); // S1.37a: a run's contribution shares (summary, S1.44b, S1.46b)
        services.TryAddScoped<IContributionService, Contributions.ContributionService>(); // S1.37a: the summary and the who-may-be-missing list
        services.TryAddScoped<Gratuity.GratuityCalculator>(); // S1.37b: the gratuity of a person on a date (settlement S1.43, accrual S1.44b, HR's figure)
        services.TryAddScoped<IGratuityCalculator>(sp => sp.GetRequiredService<Gratuity.GratuityCalculator>());
        // S1.44b: the liability accrual (the job in the worker, the endpoints in the API) and the gratuity as its first calculator; a kind without a calculator is reported as rule not configured.
        services.TryAddScoped<Erp.Hrm.Application.Compensation.ILiabilityService, Compensation.LiabilityService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Hrm.Contracts.Compensation.ILiabilityCalculator, Compensation.GratuityLiabilityCalculator>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Hrm.Contracts.Compensation.ILiabilityCalculator, Leave.LeaveLiabilityCalculator>()); // S1.73b: leave encashment liability per period (LVE-13)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISettlementCalculator, Gratuity.GratuityCalculator>(sp => sp.GetRequiredService<Gratuity.GratuityCalculator>()));
        services.TryAddScoped<IGratuityService, Gratuity.GratuityService>();
        services.TryAddScoped<IContributionPreviewService, Contributions.ContributionPreviewService>(); // S1.37b: the impact preview of new scheme and table versions

        // S1.38a: validation and flags, variance, review and the approval of a run (the outcome handler wherever a decision is made).
        services.TryAddScoped<Stages.PayVarianceReader>();
        services.TryAddScoped<Stages.PayRunStageService>();
        services.TryAddScoped<IPayRunStageService>(sp => sp.GetRequiredService<Stages.PayRunStageService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, Stages.PayRunApprovalHandler>());

        // S1.38b: paid and posted, reported by S1.40 and S1.45 in either host (the lock, reopen and close are the API host's, PayServices.AddHrmPayrollApi).
        services.TryAddScoped<IPayRunStages, Stages.PayRunStages>();

        // S1.39a: pending retroactive adjustments into the next open run, the consumer of the causes, the payroll answer to a backdated change and the preview.
        Retro.RetroServices.AddHrmRetro(services);

        // S1.43: the settlement calculators (notice, leave encashment), the input provider of final-settlement runs and the ends of the settlement and write-off approvals.
        Settlements.SettlementServices.AddHrmSettlementEngine(services);
        return services;
    }

    /// <summary>The worker host's part (S1.35b): the engine itself and the job <c>hrm.payroll_calculate</c> that runs one lane of a calculation.</summary>
    public static IServiceCollection AddHrmPayrollEngineWorker(this IServiceCollection services)
    {
        services.AddHrmPayrollEngine();
        services.AddSingleton<Erp.Kernel.Contracts.Jobs.IJobHandler, PayrollCalculateJob>();
        Retro.RetroServices.AddHrmRetroWorker(services); // S1.39a the job hrm.retro_calculate
        return services;
    }
}
