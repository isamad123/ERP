using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>Registration of the final settlement (slice S1.43).</summary>
public static class SettlementServices
{
    /// <summary>
    /// What both hosts need (called from the payroll engine's registration): the settlement facts, the notice and leave encashment calculators beside S1.37b's gratuity one,
    /// the input provider of final-settlement runs and the ends of the two approvals.
    /// </summary>
    public static IServiceCollection AddHrmSettlementEngine(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(SettlementFacts)))
        {
            return services;
        }

        services.AddScoped<SettlementFacts>();
        services.AddScoped<ISettlementCalculator>(sp => new NoticeCalculator(sp.GetRequiredService<SettlementFacts>(), sp.GetRequiredService<HrmDbContext>(), "notice_pay"));
        services.AddScoped<ISettlementCalculator>(sp => new NoticeCalculator(sp.GetRequiredService<SettlementFacts>(), sp.GetRequiredService<HrmDbContext>(), "notice_recovery"));
        services.AddScoped<ISettlementCalculator, LeaveEncashmentCalculator>();
        services.AddScoped<ISettlementCalculator, Learning.Bonds.BondRecoveryCalculator>(); // S1.50b item 7: the bond_recovery line (R-404)
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, Learning.Bonds.BondWaiverHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, SettlementInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, SettlementApprovalHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, SettlementWriteOffHandler>());
        return services;
    }

    /// <summary>The settlement service and the merge fields of its letters (the API host, where the letter service lives).</summary>
    public static IServiceCollection AddHrmSettlements(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmSettlementEngine();
        services.TryAddScoped<ISettlementService, SettlementService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ILetterFieldSource, SettlementLetterFields>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ILetterFieldSource, SalaryLetterFields>()); // G9 (R-3300): the salary of a certificate, an offer, an appointment, an increment
        return services;
    }
}
