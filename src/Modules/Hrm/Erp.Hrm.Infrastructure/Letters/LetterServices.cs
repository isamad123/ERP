using Erp.Hrm.Application.Letters;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>Registration of letters (slice S1.24b).</summary>
public static class LetterServices
{
    /// <summary>The letter service, its contract, file owner, template data and approval end (the API host).</summary>
    public static IServiceCollection AddHrmLetters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<LetterAccess>();
        services.AddScoped<LetterIssuing>();
        services.AddScoped<LetterMergeFields>();
        services.AddScoped<ILetterService, LetterService>();
        services.AddScoped<IEmployeeLetters, EmployeeLettersAdapter>();
        services.AddScoped<IAttachmentOwner, LetterAttachmentOwner>();
        services.AddScoped<ITemplateDataProvider, LetterDataProvider>();
        return services;
    }

    /// <summary>The approval end of letters (both hosts: decided in the API host, escalated in the worker).</summary>
    public static IServiceCollection AddHrmLettersOutcome(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWorkflowOutcomeHandler, LetterWorkflowHandler>();
        return services;
    }
}
