using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;

namespace Erp.Hrm.Application.Checklists;

/// <summary>Checklist templates (slice S1.25a Build item 1; FR-HRM-ONB-01, ONB-04). Every answer is a <see cref="PeopleResult"/> the endpoints turn into HTTP.</summary>
public interface IChecklistTemplateService
{
    Task<PeopleResult> ListAsync(string? kind, bool includeInactive, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(TemplateWrite request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, TemplateWrite request, CancellationToken cancellationToken);

    /// <summary>Retires a template: checklists already made keep working, no new one is made from it.</summary>
    Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>Checklists and their items (slice S1.25a Build items 2 and 3; FR-HRM-ONB-01, ONB-04).</summary>
public interface IChecklistService
{
    /// <summary>The checklists the caller may see by the data scope of their grant (the HR overview).</summary>
    Task<PeopleResult> OverviewAsync(ChecklistQuery query, CancellationToken cancellationToken);

    /// <summary>The checklists of one employment with their items the caller may see (progress on the profile).</summary>
    Task<PeopleResult> OfEmploymentAsync(Guid employmentId, CancellationToken cancellationToken);

    /// <summary>HR starts a checklist for an employment (the first matching template, or the one chosen).</summary>
    Task<PeopleResult> StartAsync(Guid employmentId, ChecklistStart request, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid checklistId, TaskDecision request, CancellationToken cancellationToken);

    /// <summary>The caller's checklist tasks (their own and the unclaimed ones of their roles), or, for HR in scope, those of a checklist or employment.</summary>
    Task<PeopleResult> TasksAsync(TaskQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> ClaimAsync(Guid itemId, CancellationToken cancellationToken);

    Task<PeopleResult> DoneAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken);

    Task<PeopleResult> NotApplicableAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken);

    Task<PeopleResult> WaiveAsync(Guid itemId, TaskDecision request, CancellationToken cancellationToken);
}
