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

    public static IReadOnlyList<string> HandWritten { get; } = [BandsRead, BandsManage, CyclesCreate, CyclesUpdate, CyclesException, CyclesApply, ProposalsUpdate, ProposalsReview];
}
