using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Compensation;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>Registers the compensation services of slice S1.44a (bands, increment cycles, benefits) for the API host.</summary>
public static class CompensationServices
{
    public static IServiceCollection AddHrmCompensation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IBandService, BandService>();
        services.AddScoped<IIncrementService, IncrementService>();
        services.AddScoped<Erp.Kernel.Contracts.Workflow.IWorkflowOutcomeHandler, IncrementProposalHandler>(); // the end of the approval of an increment
        services.AddScoped<IBenefitService, BenefitService>(); // S1.44a item 3 benefits: plans, enrolments, claims
        services.AddScoped<Erp.Kernel.Contracts.Documents.IAttachmentOwner, BenefitClaimAttachmentOwner>(); // proof files of claims (owner type hrm.benefit_claims)
        // S1.44b: provident fund (accounts, statements, held entries and allocations), liabilities (also in the worker, the engine registers them), total rewards statements.
        services.AddScoped<FundStatementReader>();
        services.AddScoped<IFundService, FundService>();
        services.AddScoped<Erp.Kernel.Contracts.Documents.ITemplateDataProvider, FundStatementTemplateData>();
        services.AddScoped<Erp.Kernel.Contracts.Access.IHeldChangeHandler, FundEntryHandler>();
        services.AddScoped<IProvidentFundBalances, ProvidentFundBalances>();
        services.AddScoped<RewardsStatementReader>();
        services.AddScoped<IRewardsService, RewardsService>();
        services.AddScoped<Erp.Kernel.Contracts.Documents.ITemplateDataProvider, RewardsTemplateData>();
        return services;
    }

    /// <summary>The job of the liability accrual (the worker host).</summary>
    public static IServiceCollection AddHrmCompensationWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<Erp.Kernel.Contracts.Jobs.IEventConsumer, IncrementRatingConsumer>(); // G34: a calibration reaches the raises that wait
        services.AddSingleton<Erp.Kernel.Contracts.Jobs.IJobHandler, LiabilityAccrualJob>();
        services.AddSingleton<Erp.Kernel.Contracts.Jobs.IJobHandler, FundTransferJob>(); // S1.83f: the fund accounts of people who moved to another company
        return services;
    }
}
