using Erp.Hrm.Application.Recruitment;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>Registers recruitment part a (slice S1.66a): requisitions, postings, candidates and applications, the public careers service and the requisition approval's end.</summary>
public static class RecruitmentServices
{
    /// <summary>The API host: the services, the careers gate and keys, the file owner and the requisition approval's end.</summary>
    public static IServiceCollection AddHrmRecruitment(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IRequisitionService, RequisitionService>();
        services.AddScoped<IPostingService, PostingService>();
        services.AddScoped<ICandidateService, CandidateService>();
        services.AddScoped<CareersGate>();
        services.AddScoped<CareersKeys>();
        services.AddScoped<ApplicationUploading>();
        services.AddScoped<ICareersService, CareersService>();
        services.AddScoped<IAttachmentOwner, ApplicationFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, RequisitionHandler>();
        return services;
    }

    /// <summary>The worker host: the requisition approval's end (escalation decides there, S1.53b R-576) and the file owner (the scan job).</summary>
    public static IServiceCollection AddHrmRecruitmentWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ApplicationUploading>();
        services.AddScoped<IAttachmentOwner, ApplicationFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, RequisitionHandler>();
        return services;
    }
}
