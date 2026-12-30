using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Erp.Hrm.Infrastructure.Payroll.Journal;
using Erp.Hrm.Infrastructure.Payroll.Parallel;
using Erp.Hrm.Infrastructure.Payroll.WhatIf;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>Registers the pay set-up services of slices S1.34a and S1.34b (called from the HR employment registration of each host).</summary>
public static class PayServices
{
    /// <summary>The readiness registry (embedded <c>Access/pay-readiness.json</c>).</summary>
    public static string ReadinessManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.pay-readiness.json");

    /// <summary>The HR set-up manifest (embedded <c>Access/setup-tasks.json</c>, S1.38b): the go-live milestone that payroll finalization needs.</summary>
    public static string SetupManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.setup-tasks.json");

    /// <summary>Pay groups, the calendar and the readiness checklist for the API host.</summary>
    public static IServiceCollection AddHrmPayrollApi(this IServiceCollection services)
    {
        services.AddSingleton(new PayReadinessRegistry(ReadinessManifest));
        services.AddScoped<IPayGroupService, PayGroupService>();
        services.AddScoped<IPayCalendarService, PayCalendarService>();
        Engine.PayEngineServices.AddHrmPayrollEngine(services); // S1.35a runs, calculation, inputs
        services.AddScoped<IPayComponentService, PayComponentService>();
        services.AddScoped<ISalaryStructureService, SalaryStructureService>();
        services.AddScoped<ICompensationService, CompensationService>();
        services.AddScoped<IHeldChangeHandler, StructureChangeHandler>();
        services.AddScoped<IHeldChangeHandler, CompensationChangeHandler>();
        services.AddScoped<IHeldChangeHandler, PayGroupEarlyReleaseHandler>(); // S1.82a: early salary release is switched on or off by two people
        services.AddScoped<IHeldChangeHandler, PayGroupThresholdHandler>(); // S1.38a review finding 1: the approval threshold waits for a second person
        services.AddScoped<IPayPeriodRateService, PayPeriodRateService>(); // S1.75b: the exchange rate of a pay period, always approved by a second person
        services.AddScoped<IHeldChangeHandler, PayPeriodRateHandler>();
        services.AddScoped<IPayCompaniesService, PayCompaniesService>(); // S1.75b: every company's payroll on one screen
        services.AddScoped<IPayReadinessCheck, BankDataCompleteCheck>();
        services.AddScoped<IPayReadinessCheck, StructuresAssignedCheck>();
        services.AddScoped<IPayReadinessCheck, PayGroupsAssignedCheck>(); // G6 (R-3284): nobody employed is in no pay group
        services.AddScoped<IPayReadinessCheck, Attendance.AttendanceLockedCheck>(); // S1.31 (FR-XM-26)
        services.AddScoped<IPayReadinessCheck, Engine.InputsDecidedCheck>(); // R-3612: no one-time input of the period waits for a payroll manager
        services.AddScoped<IPayReadinessCheck, Stages.PayChecksConfiguredCheck>(); // S1.38a the payroll checks' settings (ruling Q2, R-243)
        Compensation.CompensationServices.AddHrmCompensation(services); // S1.44a bands, increment cycles, benefits
        services.AddScoped<Application.Choices.IFormChoiceService, Choices.FormChoiceService>(); // gap part G2: names for the forms that choose a linked record
        services.AddHrmLoans(); // S1.41 loan types, applications, recovery and reports
        services.AddHrmJournal(); // S1.45 journal export
        services.AddHrmPayments(); // S1.40a payment batches, bank files, status and failed payments
        services.AddHrmPayslips(); // S1.40b payslips, the protected copy, notices and the payroll reports
        services.AddHrmParallelRuns(); // S1.62a the parallel-run comparison, its mappings, sign-off and readiness item
        services.AddHrmWhatIf(); // S1.75a the what-if simulation and its export
        services.AddScoped<IPayslipService, Payslips.PayslipService>();
        services.AddScoped<IMyPayService, Payslips.MyPayService>(); // S1.68d: the phone's own pay summary
        services.AddScoped<IPayrollReportService>(sp => sp.GetRequiredService<Payslips.PayrollReportService>());
        services.AddScoped<IPayExceptionService, Exceptions.PayExceptionService>(); // G7 (B77, R-3766)

        // S1.38b: lock and finalize, the reopen request and its second person, close; the HR go-live milestone that the lock needs (S1.18 ruling Q4).
        services.AddSingleton(new Erp.Kernel.Contracts.Setup.SetupManifestSource(SetupManifest));
        Setup.HrmReadinessServices.AddHrmReadinessChecks(services); // G16: the items of the manifest
        services.AddScoped<Stages.PayRunFinalizeService>();
        services.AddScoped<IPayRunFinalizeService>(sp => sp.GetRequiredService<Stages.PayRunFinalizeService>());
        services.AddScoped<IHeldChangeHandler, Stages.PayRunReopenHandler>();

        // S1.39b: holds and their release, reversal before payment, bonus batches, deferral or cancellation of an adjustment (each decided by a second person), off-cycle cancel.
        services.AddScoped<ISalaryHoldService, OffCycle.SalaryHoldService>();
        services.AddScoped<IResultReversalService, OffCycle.ResultReversalService>();
        services.AddScoped<IBonusBatchService, OffCycle.BonusBatchService>();
        services.AddScoped<IRetroAdjustmentService, Retro.RetroAdjustmentService>();
        services.AddScoped<IOffCycleRunService, OffCycle.OffCycleRunService>();
        services.AddScoped<IPaymentRunQueries, OffCycle.PaymentRunQueries>(); // S1.62b: claims and holds waiting for an expense payment or held-salary release run
        services.AddScoped<IHeldChangeHandler, OffCycle.SalaryHoldReleaseHandler>();
        services.AddScoped<IHeldChangeHandler, OffCycle.ResultReversalHandler>();
        services.AddScoped<IHeldChangeHandler, OffCycle.BonusBatchHandler>();
        services.AddScoped<IHeldChangeHandler, Retro.RetroAdjustmentChangeHandler>();
        Tax.TaxServices.AddHrmTaxApi(services); // S1.36b declarations, previous employers, preview, table versions
        Funds.CompanyFundServices.AddHrmCompanyFunds(services); // S1.54d company-level funds, their file owner and exports
        Settlements.SettlementServices.AddHrmSettlements(services); // S1.43 final settlement, its letters' merge fields
        return services;
    }

    /// <summary>
    /// The payment services of slice S1.40a: batches and bank files, status import and failed payments, the bank file's template data and its file owner. Registered for the API host (the
    /// template service lives there); the paid move of a run is <c>IPayRunStages</c>, which both hosts have.
    /// </summary>
    public static IServiceCollection AddHrmPayments(this IServiceCollection services)
    {
        services.AddScoped<Payments.PaymentFiles>();
        services.AddScoped<IPaymentBatchService, Payments.PaymentBatchService>();
        services.AddScoped<IPaymentStatusService, Payments.PaymentStatusService>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, Payments.PaymentFileOwner>();
        services.AddScoped<Payments.PaymentBatchTemplateData>();
        services.AddScoped<Kernel.Contracts.Documents.ITemplateDataProvider>(s => s.GetRequiredService<Payments.PaymentBatchTemplateData>());
        return services;
    }

    /// <summary>
    /// The payslip pieces both hosts need (slice S1.40b): the template data and file owner of a pay result, the protected-copy tool, the generator, the payroll reports and their export readers.
    /// The API host adds the services on top (<see cref="AddHrmPayrollApi"/>), the worker host the jobs (<see cref="AddHrmPayrollWorker"/>).
    /// </summary>
    public static IServiceCollection AddHrmPayslips(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(Payslips.PayslipFiles)))
        {
            return services;
        }

        services.AddSingleton(sp => Payslips.PdfProtectorOptions.From(key => sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()[key]));
        services.AddSingleton<Payslips.IPdfProtector, Payslips.QpdfProtector>();
        services.AddScoped<Payslips.PayslipFiles>();
        services.AddScoped<Payslips.PayslipAccess>();
        services.AddScoped<Payslips.PayslipYtd>();
        services.AddScoped<Payslips.PayslipNotifier>();
        services.AddScoped<Payslips.PayslipPasswords>();
        services.AddScoped<Payslips.PayslipGenerator>();
        services.AddScoped<Payslips.PayrollReportService>();
        services.AddScoped<Kernel.Contracts.Documents.IAttachmentOwner, Payslips.PayslipFileOwner>();
        services.AddScoped<Kernel.Contracts.Documents.ITemplateDataProvider, Payslips.PayslipTemplateData>();
        foreach (var code in PayrollReportCodes.All)
        {
            services.AddScoped<Kernel.Contracts.Itg.IExportRowReader>(sp => new Payslips.PayrollReportExportReader(sp, code));
        }

        return services;
    }

    /// <summary>
    /// The loan services of slice S1.41: types, applications and their approval, the payout, receipts, the reports, the payroll input provider (due installments become deductions),
    /// the posting of a locked run and the clearance contract. The provider and the posting are also what the worker host needs; both hosts call this through the HR registration.
    /// </summary>
    public static IServiceCollection AddHrmLoans(this IServiceCollection services)
    {
        services.AddScoped<LoanFacts>();
        services.AddScoped<ILoanTypeService, LoanTypeService>();
        services.AddScoped<ILoanService, LoanService>();
        services.AddScoped<ILoanReportService, LoanReportService>();
        services.AddScoped<IPayReadinessCheck, ClaimsApprovedCheck>(); // G6 (R-3287): the readiness item claims_approved
        services.AddScoped<IPayReadinessCheck, LoansUpdatedCheck>(); // the readiness item loans_updated
        services.AddScoped<IWorkflowOutcomeHandler, LoanApplicationHandler>();
        services.AddPayRequestAmounts(); // S1.93: who reads the amounts of a request besides its approver
        services.AddScoped<ILoanChangeService, LoanChangeService>(); // S1.75c loan changes: the employee's request and HR's hold, release and move
        services.AddScoped<IWorkflowOutcomeHandler, LoanChangeHandler>();
        services.AddScoped<ILoanTransferService, LoanTransfer.LoanTransferService>(); // S1.75b (FR-XM-30): a loan moves with its borrower to another company
        services.AddScoped<IEventConsumer, LoanTransfer.LoanTransferConsumer>();
        services.AddScoped<IHeldChangeHandler, LoanReceiptHandler>();
        services.AddScoped<IOutstandingLoans, OutstandingLoans>();
        return services;
    }

    /// <summary>The daily cut-off reminder job of the worker host.</summary>
    public static IServiceCollection AddHrmPayrollWorker(this IServiceCollection services)
    {
        services.AddSingleton<IJobHandler, PayCutoffReminderJob>();
        services.AddSingleton<IJobHandler, LoanTransfer.LoanTransferJob>(); // S1.75b (R-2181) the loans of people who moved to another company
        services.AddHrmPayslips(); // S1.40b the generator and its template data and file owner
        services.AddSingleton<IJobHandler, Payslips.PayslipGenerateJob>(); // S1.40b payslip PDFs of a locked run
        services.AddSingleton<IJobHandler, Payslips.PayslipEmailJob>(); // S1.40b notices
        Compensation.CompensationServices.AddHrmCompensationWorker(services); // S1.44b the daily liability accrual
        Engine.PayEngineServices.AddHrmPayrollEngineWorker(services); // S1.35b the calculation's job (lanes, chunks, checkpoints)
        Tax.TaxServices.AddHrmTax(services); // S1.36b the declaration request's end (escalation) and its file owners
        Tax.TaxServices.AddHrmTaxWorker(services); // S1.54d the daily taxpayer class job
        Funds.CompanyFundServices.AddHrmCompanyFunds(services); // S1.54d the fund exports (the worker makes the file)
        services.AddHrmParallelRuns(); // S1.62a the differences export (the worker makes the file) and the sign-off's end
        services.AddHrmWhatIf(); // S1.75a the simulation's export (the worker makes the file)
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(PayServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
