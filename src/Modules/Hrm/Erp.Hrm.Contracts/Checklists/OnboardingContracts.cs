namespace Erp.Hrm.Contracts.Checklists;

/// <summary>
/// Permissions of the buddy and pre-boarding extensions (slice S1.73b; FR-HRM-ONB-02, ONB-10). The pre-boarding page of a new hire needs no new permission: it reads the person's own checklist
/// items with <c>hrm.checklist_items.read</c>, which every employee holds.
/// </summary>
public static class OnboardingPermissions
{
    /// <summary>Read the buddy of an employment (the generated read of <c>hrm.onboarding_buddies</c>, inside the data scope).</summary>
    public const string BuddiesRead = "hrm.onboarding_buddies.read";

    /// <summary>Name or end the buddy of a new hire (HR).</summary>
    public const string BuddiesManage = "hrm.onboarding_buddies.manage";

    /// <summary>A person sees the new hires they are buddy to (every employee holds it).</summary>
    public const string BuddiesReadOwn = "hrm.onboarding_buddies.read_own";

    /// <summary>The hand-written codes, kept in step with <c>Access/permissions.json</c>.</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [BuddiesManage, BuddiesReadOwn];
}

/// <summary>Events of onboarding extras (payloads are snake_case ids and the texts the notification catalogue shows).</summary>
public static class OnboardingEvents
{
    public const string AggregateType = "hrm.onboarding_buddy";

    /// <summary>A buddy was named for a new hire: told to the buddy and the new hire.</summary>
    public const string BuddyAssigned = "hrm.onboarding.buddy_assigned";
}

/// <summary>Error titles of buddies and pre-boarding (localization keys, <c>Checklists/Localization/checklists.*.json</c>).</summary>
public static class OnboardingErrors
{
    public const string BuddySelf = "errors.hrm.onboarding.buddy_self";
    public const string BuddyCompany = "errors.hrm.onboarding.buddy_company";
    public const string BuddyNotActive = "errors.hrm.onboarding.buddy_not_active";
    public const string HireNotCurrent = "errors.hrm.onboarding.hire_not_current";
    public const string NoActiveBuddy = "errors.hrm.onboarding.no_active_buddy";
    public const string NotAForm = "errors.hrm.onboarding.not_a_form";
    public const string FormMissing = "errors.hrm.onboarding.form_missing";
    public const string NotYourItem = "errors.hrm.onboarding.not_your_item";
}

/// <summary>Names a buddy for a new hire (the buddy is a current employment of the same company).</summary>
public sealed record BuddyAssign(Guid? BuddyEmploymentId, string? Reason);

/// <summary>Ends the buddy of a new hire.</summary>
public sealed record BuddyEnd(string? Reason);
