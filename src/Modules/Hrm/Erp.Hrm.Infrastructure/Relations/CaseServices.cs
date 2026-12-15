using Erp.BuildingBlocks.Application.Audit;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Workflow;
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
        return services;
    }

    /// <summary>The worker host: everything of <see cref="AddHrmCases"/> and the jobs <c>hrm.case_chain_verify</c> and <c>hrm.case_deadlines</c>.</summary>
    public static IServiceCollection AddHrmCasesWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmCases();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseChainVerifyJob>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobHandler, CaseDeadlineJob>());
        return services;
    }
}

/// <summary>
/// The change log and access log list case records only to the designated auditors (<c>hrm.cases.audit</c>; review S1.72 M8, BR-14, R-1209): a tenant
/// administrator or the kernel's auditor role who is not designated finds no entry showing that a case exists, who opened it or who is on its team.
/// </summary>
internal sealed class CaseAuditRestriction : IRestrictedAuditEntities
{
    public IReadOnlySet<string> EntityTypes { get; } = new HashSet<string>(StringComparer.Ordinal) { "hrm.cases", "hrm.case_members", "hrm.case_notes", "hrm.case_stage_log" };

    public string Permission => CasePermissions.Audit;
}
