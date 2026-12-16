using Erp.Hrm.Contracts.Checklists;

namespace Erp.Hrm.Application.Checklists;

/// <summary>What the buddy rules need to know of one employment.</summary>
public sealed record BuddyFacts(Guid EmploymentId, Guid CompanyId, string Status);

/// <summary>
/// The buddy rules of slice S1.73b (FR-HRM-ONB-10, R-1275), pure: a buddy is never the new hire, belongs to the same company and is working now (<c>active</c>); the new hire is a current employment
/// that has not left (<c>pre_joining</c> or <c>active</c>). No number is built in.
/// </summary>
public static class OnboardingRules
{
    /// <summary>The refusal key of naming <paramref name="buddy"/> the buddy of <paramref name="hire"/>, or null.</summary>
    public static string? BuddyCheck(BuddyFacts hire, BuddyFacts buddy)
    {
        ArgumentNullException.ThrowIfNull(hire);
        ArgumentNullException.ThrowIfNull(buddy);
        return hire.EmploymentId == buddy.EmploymentId ? OnboardingErrors.BuddySelf
            : hire.CompanyId != buddy.CompanyId ? OnboardingErrors.BuddyCompany
            : hire.Status is not ("pre_joining" or "active") ? OnboardingErrors.HireNotCurrent
            : buddy.Status != "active" ? OnboardingErrors.BuddyNotActive
            : null;
    }
}
