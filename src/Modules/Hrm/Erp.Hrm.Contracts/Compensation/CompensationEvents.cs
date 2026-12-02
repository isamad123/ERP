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

/// <summary>Benefit claims (slice S1.44a Build item 3, FR-HRM-CMP-05): the owner type of the proof files, read when a claim is decided.</summary>
public static class BenefitClaimEvents
{
    public const string OwnerType = "hrm.benefit_claims";
}
