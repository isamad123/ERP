namespace Erp.Hrm.Contracts.Compensation;

/// <summary>
/// Events and the document type of the increment cycles (slice S1.44a Build item 2, CR-100 S1.44a detail e; FR-HRM-CMP-02). <c>hrm.increment.applied</c> is raised once per person, in the
/// transaction of the compensation revision that applies the raise (so a held revision raises it when the second person approves). The revision itself also raises
/// <c>hrm.compensation.changed</c>, which S1.39a turns into arrears when the date is backdated: nothing here works out arrears.
/// </summary>
public static class IncrementEvents
{
    public const string Applied = "hrm.increment.applied";

    public const string DocumentType = "hrm.increment_proposal";

    public const string AggregateType = "hrm.increment_proposal";

    /// <summary>The reason code of the salary revision an increment writes.</summary>
    public const string ReasonCode = "increment";
}

/// <summary>
/// Benefit claims (slice S1.44a Build item 3, FR-HRM-CMP-05): the owner type of the proof files, read when a claim is decided. G8 (CR-236): the events of a decision and the source of the payroll
/// input that pays an approved claim.
/// </summary>
public static class BenefitClaimEvents
{
    public const string OwnerType = "hrm.benefit_claims";

    public const string AggregateType = "hrm.benefit_claim";

    /// <summary>Written when a claim the company pays is approved (FR-XM-27): plan code, amount and claim number for the journal; no person, patient or reason.</summary>
    public const string Approved = "hrm.benefit_claim.approved";

    /// <summary>The notice to HR that a claim waits: the claim number and the link, not whose it is or what for. Neither the person nor whoever entered it is told.</summary>
    public const string Submitted = "hrm.benefit_claim.submitted";

    /// <summary>The notice to the person that their claim was decided: the claim number and the link, nothing of the decision (R-3315).</summary>
    public const string Decided = "hrm.benefit_claim.decided";

    /// <summary>Source type of the payroll input written for a claim (<c>hrm.pay_inputs.source_type</c>).</summary>
    public const string PayInputSource = "benefit_claim";
}
