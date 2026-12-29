using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Infrastructure.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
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
        services.AddSingleton<IJobBoardPublisher, FileFeedPublisher>();
        services.AddScoped<ICareersService, CareersService>();
        services.AddScoped<IAttachmentOwner, ApplicationFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, RequisitionHandler>();
        services.AddRecruitmentPartB();
        services.AddRecruitmentPartC();
        services.AddRecruitmentPartD();
        return services;
    }

    /// <summary>Recruitment part b (slice S1.66b): pipelines and the board, interviews, scorecards, assessments, checks, resume suggestions, duplicates and the merge approval.</summary>
    private static IServiceCollection AddRecruitmentPartB(this IServiceCollection services)
    {
        services.AddScoped<ApplicationFlow>();
        services.AddScoped<IPipelineService, PipelineService>();
        services.AddScoped<IInterviewService, InterviewService>();
        services.AddScoped<IScorecardService, ScorecardService>();
        services.AddScoped<IAssessmentService, AssessmentService>();
        services.AddScoped<IReferenceCheckService, ReferenceCheckService>();
        services.AddScoped<ICandidateTools, CandidateTools>();
        services.AddSingleton<IResumeParser, LocalResumeParser>();
        services.AddScoped<IAttachmentOwner, AssessmentFileOwner>();
        services.AddScoped<IAttachmentOwner, ReferenceCheckFileOwner>();
        services.AddScoped<IHeldChangeHandler, CandidateMergeHandler>();
        return services;
    }

    /// <summary>Recruitment part c (slice S1.66c): offers, the public offer page, talent pools, retention and erasure.</summary>
    private static IServiceCollection AddRecruitmentPartC(this IServiceCollection services)
    {
        services.AddScoped<IOfferService, OfferService>();
        services.AddScoped<IOfferPublicService, OfferPublicService>();
        services.AddScoped<ITalentPoolService, TalentPoolService>();
        services.AddRecruitmentRetention();
        services.AddScoped<IWorkflowOutcomeHandler, OfferHandler>();
        return services;
    }

    private static IServiceCollection AddRecruitmentRetention(this IServiceCollection services)
    {
        services.AddScoped<CandidateRetention>();
        services.AddScoped<ICandidateRetention>(p => p.GetRequiredService<CandidateRetention>());
        services.AddSingleton<IAuditAnonymity, RecruitmentAuditAnonymity>(); // the free text of interviews, scorecards and assessments never reaches the change log (review S1.66c H1)
        return services;
    }

    /// <summary>The worker host: the requisition approval's end (escalation decides there, S1.53b R-576) and the file owner (the scan job).</summary>
    public static IServiceCollection AddHrmRecruitmentWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<ApplicationUploading>();
        services.AddScoped<IAttachmentOwner, ApplicationFileOwner>();
        services.AddScoped<IWorkflowOutcomeHandler, RequisitionHandler>();
        services.AddScoped<IAttachmentOwner, AssessmentFileOwner>(); // the scan job reads every owner
        services.AddScoped<IAttachmentOwner, ReferenceCheckFileOwner>();
        services.AddScoped<IHeldChangeHandler, CandidateMergeHandler>();
        services.AddSingleton<IJobHandler, InterviewReminderJob>();
        services.AddScoped<IWorkflowOutcomeHandler, OfferHandler>(); // escalation decides there too (S1.53b R-576)
        services.AddRecruitmentRetention();
        services.AddSingleton<IJobHandler, OfferExpiryJob>();
        services.AddSingleton<IJobHandler, CandidateRetentionJob>();
        services.AddScoped<IRecruitmentReportService, RecruitmentReportService>(); // the export job reads the reports as the person who asked (S1.66d)
        services.AddRecruitmentExports();
        return services;
    }

    /// <summary>Recruitment part d (slice S1.66d): internal postings for employees, the recruitment reports with their exports, the typed costs of hiring.</summary>
    private static IServiceCollection AddRecruitmentPartD(this IServiceCollection services)
    {
        services.AddScoped<IInternalJobService, InternalJobService>();
        services.AddScoped<IRecruitmentTemplates, RecruitmentTemplates>(); // G15
        services.AddScoped<IRecruitmentReportService, RecruitmentReportService>();
        services.AddScoped<IRequisitionCostService, RequisitionCostService>();
        services.AddRecruitmentExports();
        return services;
    }

    private static IServiceCollection AddRecruitmentExports(this IServiceCollection services)
    {
        services.AddScoped<Kernel.Contracts.Itg.IExportRowReader, CandidateExportReader>();
        foreach (var code in RecruitmentReportCodes.All)
        {
            services.AddPlainExport(sp => new RecruitmentReportExportReader(sp, code), RequisitionCostNames.Table); // R-3199
        }

        return services;
    }
}
