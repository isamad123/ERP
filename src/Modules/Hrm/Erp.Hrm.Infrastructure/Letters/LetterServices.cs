using Erp.Hrm.Application.Letters;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>Registration of letters (slice S1.24b).</summary>
public static class LetterServices
{
    /// <summary>The letter service, its contract, file owner, template data and approval end (the API host).</summary>
    public static IServiceCollection AddHrmLetters(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<LetterAccess>();
        services.AddScoped<LetterIssuing>();
        services.TryAddScoped<LetterMergeFields>();
        services.TryAddScoped<LetterTypes>();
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
        services.TryAddScoped<LetterAccess>(); // the approver of a letter that states the salary is asked for their right to see it (G9)
        services.TryAddScoped<LetterMergeFields>();
        services.TryAddScoped<LetterTypes>();
        services.AddScoped<IWorkflowOutcomeHandler, LetterWorkflowHandler>();
        services.AddScoped<IWorkflowOutcomeHandler, SalaryLetterWorkflowHandler>();
        return services;
    }
}
