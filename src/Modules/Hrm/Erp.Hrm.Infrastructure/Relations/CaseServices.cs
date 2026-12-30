using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>Registration of employee-relations cases (slice S1.72a).</summary>
public static class CaseServices
{
    /// <summary>Both hosts: the case type and case services, the end of a case decision (the worker decides on escalation, S1.53b R-576) and the owner of a case's files.</summary>
    public static IServiceCollection AddHrmCases(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<CaseCalendar>();
        services.TryAddScoped<ICaseTypeService, CaseTypeService>();
        services.TryAddScoped<ICaseService, CaseService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IWorkflowOutcomeHandler, CaseDecisionHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, CaseFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRestrictedAuditEntities, CaseAuditRestriction>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOwnMatterAuditEntities, OwnCaseEntries>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditAnonymity, CaseAuditText>()); // S1.72b review M3: no case reason in the change log

        // S1.72b (CR-166): conflicts of interest, case documents and their files, exports, the anonymous-report API and held changes of case types.
        services.TryAddScoped<CaseConflicts>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITemplateDataProvider, CaseNoteTemplateData>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, CaseNoteFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAttachmentOwner, CaseExportFileOwner>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IHeldChangeHandler, CaseTypeChangeHandler>());
        services.TryAddSingleton<AnonymousReportLimiter>();
        services.TryAddScoped<Recruitment.CareersGate>();
        services.TryAddScoped<Recruitment.CareersKeys>();
        services.TryAddScoped<IAnonymousReports, AnonymousReportService>();
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmCases"/> and the jobs <c>hrm.case_chain_verify</c>, <c>hrm.case_deadlines</c> and (S1.72b) <c>hrm.case_retention</c>.</summary>
    public static IServiceCollection AddHrmCasesWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmCases();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseChainVerifyJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseDeadlineJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseRetentionJob>()); // S1.72b
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseAnonymousNoticeJob>()); // S1.72b review R-1309 (M4): anonymous reports are announced daily
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseIntakeCheckJob>()); // part G12 (B46): HR is told of a kind of complaint nobody can take in
        return services;
    }
}

/// <summary>
/// A party finds no entry of their case in the change log or the access log, a designated auditor neither (slice X2, review point R-3775; R-1192): the case, its members, notes, stages, actions,
/// exports and the sender of an anonymous report. A party is recognised by the person, as everywhere.
/// </summary>
internal sealed class OwnCaseEntries(HrmDbContext db, ICurrentActor actor) : IOwnMatterAuditEntities
{
    public async Task<IReadOnlyCollection<Guid>> OwnMattersAsync(CancellationToken cancellationToken)
    {
        var all = db.Set<Case>().AsNoTracking();
        var others = CaseParties.NotPartyTo(db, all, actor.UserId).Select(c => c.Id);
        var own = await all.Where(c => !others.Contains(c.Id)).Select(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (own.Count == 0)
        {
            return own;
        }

        IQueryable<Guid>[] parts =
        [
            db.Set<CaseMember>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
            db.Set<CaseNote>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
            db.Set<CaseStageLog>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
            db.Set<CaseAction>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
            db.Set<CaseExport>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
            db.Set<CaseAnonymousReporter>().Where(x => own.Contains(x.CaseId)).Select(x => x.Id),
        ];
        foreach (var part in parts)
        {
            own.AddRange(await part.ToListAsync(cancellationToken).ConfigureAwait(false));
        }

        return own;
    }
}

/// <summary>
/// The change log and access log list case records only to the designated auditors (<c>hrm.cases.audit</c>; review S1.72 M8, BR-14, R-1209): a tenant
/// administrator or the kernel's auditor role who is not designated finds no entry showing that a case exists, who opened it or who is on its team.
/// </summary>
internal sealed class CaseAuditRestriction : IRestrictedAuditEntities
{
    public IReadOnlySet<string> EntityTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "hrm.cases", "hrm.case_members", "hrm.case_notes", "hrm.case_stage_log", "hrm.case_actions", "hrm.case_exports", "hrm.case_anonymous_reporters" };

    public string Permission => CasePermissions.Audit;
}
