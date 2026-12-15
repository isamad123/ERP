using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;

namespace Erp.Hrm.Application.Checklists;

/// <summary>
/// The buddy of a new hire and the pre-boarding page (slice S1.73b; FR-HRM-ONB-02, ONB-10, R-1274 to R-1278). The 30-60-90 day plan, the scheduled check-ins and the new-hire surveys are items of the
/// onboarding checklist (S1.25a: due dates relative to joining, owners, reminders), an item may name an action (<see cref="ChecklistActionKinds"/>); the pre-boarding page shows a person's own items
/// with whether what each asks for is really there.
/// </summary>
public interface IOnboardingService
{
    /// <summary>The buddies (current and past) of an employment, newest first; needs <c>hrm.onboarding_buddies.read</c> and the employment in the caller's data scope.</summary>
    Task<PeopleResult> BuddiesOfAsync(Guid employmentId, CancellationToken cancellationToken);

    /// <summary>Names the buddy of a new hire; the earlier buddy, if any, is ended in the same transaction. Needs <c>hrm.onboarding_buddies.manage</c>.</summary>
    Task<PeopleResult> AssignBuddyAsync(Guid employmentId, BuddyAssign request, CancellationToken cancellationToken);

    /// <summary>Ends the current buddy of a new hire. Needs <c>hrm.onboarding_buddies.manage</c>.</summary>
    Task<PeopleResult> EndBuddyAsync(Guid employmentId, BuddyEnd request, CancellationToken cancellationToken);

    /// <summary>The new hires the caller is the current buddy of: number, name, joining date and counts of open and overdue items, never what an item says.</summary>
    Task<PeopleResult> MyBuddiesAsync(CancellationToken cancellationToken);

    /// <summary>The caller's own onboarding items (every action, with whether it is done), their buddy and days to joining.</summary>
    Task<PeopleResult> MyPreboardingAsync(CancellationToken cancellationToken);

    /// <summary>Starts (or finds) the response of the caller's own form or survey item, for the existing form screen to fill; answers its id.</summary>
    Task<PeopleResult> StartFormAsync(Guid itemId, CancellationToken cancellationToken);
}
