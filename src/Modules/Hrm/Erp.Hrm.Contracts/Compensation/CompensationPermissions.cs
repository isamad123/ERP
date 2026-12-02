namespace Erp.Hrm.Contracts.Compensation;

/// <summary>
/// Permissions of compensation (slice S1.44a, CR-100 S1.44a detail; FR-HRM-CMP-01, POS-06, GHR-06). Bands are written only by the band service (generated writes closed;
/// the code keeps the one the generated create had, because the data scope of an action is named by it); the generated read stays. Every amount is salary-class data:
/// a caller also needs the field class.
/// </summary>
public static class CompensationPermissions
{
    /// <summary>Read the pay ranges of the grades and the compa-ratio report.</summary>
    public const string BandsRead = "hrm.comp.bands.read";

    /// <summary>Set or revise the pay range of a grade from a date (the code the generated create had).</summary>
    public const string BandsManage = "hrm.salary_bands.create";

    /// <summary>Read increment cycles and proposals (the generated read's code; rows by the data scope, amounts by the salary class).</summary>
    public const string CyclesRead = "hrm.increment_cycles.read";

    /// <summary>Create an increment cycle (the code the generated create had).</summary>
    public const string CyclesCreate = "hrm.increment_cycles.create";

    /// <summary>Change, open, move on and close a cycle, and make its proposals from the eligibility rule.</summary>
    public const string CyclesUpdate = "hrm.increment_cycles.update";

    /// <summary>Record the approval of a spend beyond the cycle's budget (never the person who made the cycle: FR-XM-32).</summary>
    public const string CyclesException = "hrm.increment_cycles.exception";

    /// <summary>Apply the approved raises of a cycle in bulk; each is still a compensation revision (held for a second person while <c>hrm.pay.change_approval</c> is on).</summary>
    public const string CyclesApply = "hrm.increment_cycles.apply";

    /// <summary>Read proposals (the generated read's code).</summary>
    public const string ProposalsRead = "hrm.increment_proposals.read";

    /// <summary>A manager's recommendation on a proposal (the data scope of the action is named by this code).</summary>
    public const string ProposalsUpdate = "hrm.increment_proposals.update";

    /// <summary>HR's review: adjust, send to approval or send back.</summary>
    public const string ProposalsReview = "hrm.increment_proposals.review";

    // ----- benefits and the allowance report (S1.44a items 3 and 4; CR-100 S1.44a detail f) -----

    /// <summary>Read benefit plans (the generated read's code).</summary>
    public const string PlansRead = "hrm.benefit_plans.read";

    /// <summary>Make a benefit plan (the code the generated create had).</summary>
    public const string PlansCreate = "hrm.benefit_plans.create";

    /// <summary>Change or switch off a benefit plan.</summary>
    public const string PlansUpdate = "hrm.benefit_plans.update";

    /// <summary>Read enrolments (the generated read's code; rows by the data scope, premiums by the salary class).</summary>
    public const string EnrollmentsRead = "hrm.benefit_enrollments.read";

    /// <summary>Enrol a person, change an enrolment from a date (the code the generated create had).</summary>
    public const string EnrollmentsCreate = "hrm.benefit_enrollments.create";

    /// <summary>End an enrolment.</summary>
    public const string EnrollmentsUpdate = "hrm.benefit_enrollments.update";

    /// <summary>Read claims (the generated read's code; nobody sees another person's claims without it and the data scope).</summary>
    public const string ClaimsRead = "hrm.benefit_claims.read";

    /// <summary>Submit a claim for oneself or, by the data scope, for another.</summary>
    public const string ClaimsCreate = "hrm.benefit_claims.create";

    /// <summary>Record that an approved claim has been paid.</summary>
    public const string ClaimsUpdate = "hrm.benefit_claims.update";

    /// <summary>Approve or reject a claim (never the claimant or the person who submitted it: FR-XM-32).</summary>
    public const string ClaimsDecide = "hrm.benefit_claims.decide";

    /// <summary>Read the allowances and perquisites report (amounts also need the salary class).</summary>
    public const string AllowancesRead = "hrm.comp.allowances.read";

    public static IReadOnlyList<string> HandWritten { get; } = [BandsRead, BandsManage, CyclesCreate, CyclesUpdate, CyclesException, CyclesApply, ProposalsUpdate, ProposalsReview, PlansCreate, PlansUpdate, EnrollmentsCreate, EnrollmentsUpdate, ClaimsCreate, ClaimsUpdate, ClaimsDecide, AllowancesRead];
}
