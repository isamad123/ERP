using Erp.Hrm.Application.Compensation;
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
        return services;
    }
}
