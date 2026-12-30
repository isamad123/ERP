namespace Erp.Hrm.Contracts.Performance;

/// <summary>
/// Permissions of reviews (slice S1.49b, CR-104 S1.49b detail a; FR-HRM-PRF-04, PRF-09, GHR-02, FR-XM-32). Assignments and answers are written only by the review service (the generated
/// endpoints of <c>hrm.review_assignments</c> and <c>hrm.form_responses</c> are closed, CR-113). Who may be managed is the data scope of the grant: an employee proposes peers for themself,
/// a line manager assigns for the direct team, HR for everyone. A rater needs no scope over the person reviewed: the assignment itself is the right to answer.
/// </summary>
public static class ReviewPermissions
{
    /// <summary>Assign reviewers, propose peers, decide proposals and cancel an assignment inside the data scope of the grant.</summary>
    public const string ManageAssignments = "hrm.review_assignments.manage";

    /// <summary>Open, answer, submit or decline the reviews one is asked to give (own assignments only).</summary>
    public const string Respond = "hrm.review_assignments.respond";

    /// <summary>Ask for the sign-off of a completed manager review (line manager, HR), inside the data scope of the grant.</summary>
    public const string RequestSignoff = "hrm.review_participants.signoff";

    /// <summary>Acknowledge one's own signed-off review (employee).</summary>
    public const string Acknowledge = "hrm.review_participants.acknowledge";

    /// <summary>Read the outcome suggestions of a cycle (HR, and the increment cycle through <see cref="IReviewOutcomes"/>).</summary>
    public const string ReadOutcomes = "hrm.review_participants.outcomes";

    public static IReadOnlyList<string> HandWritten { get; } = [ManageAssignments, Respond, RequestSignoff, Acknowledge, ReadOutcomes];
}

/// <summary>Events, document types and names of reviews (slice S1.49b).</summary>
public static class ReviewEvents
{
    /// <summary>Approval route of a review's sign-off: the line manager, then HR (final). Nobody signs off their own review (FR-XM-32).</summary>
    public const string SignoffDocumentType = "hrm.review_signoff";

    /// <summary>A review was signed off for good (HR's final decision). The payload carries the final rating and score; other modules read outcomes through <see cref="IReviewOutcomes"/>.</summary>
    public const string Completed = "hrm.review.completed";

    public const string ParticipantAggregateType = "hrm.review_participant";

    public const string Self = "self";
    public const string Manager = "manager";
    public const string SkipLevel = "skip_level";
    public const string Peer = "peer";
    public const string ThreeSixty = "360";

    public const string SuggestionIncrement = "increment";
    public const string SuggestionBonus = "bonus";
    public const string SuggestionPromotion = "promotion";
    public const string SuggestionNone = "none";
}

/// <summary>
/// What a signed-off review suggests to another module (slice S1.49b Build item 7, PRF-09). Nothing here changes pay: a module that proposes increments, bonuses or promotions reads it and decides itself.
/// <c>Suggestion</c> is increment, bonus, promotion or none, from the cycle's own outcome rules (the customer's data), none when the cycle has no band for the score. <c>Eligible</c> is false when the
/// person has left or is on notice, or the review suggests nothing, and <c>NotEligibleReason</c> then says which (a message key).
/// </summary>
public sealed record ReviewOutcome(
    Guid ParticipantId,
    Guid CycleId,
    Guid CompanyId,
    Guid EmploymentId,
    string CycleName,
    string FinalRating,
    decimal FinalScore,
    string Suggestion,
    bool Eligible,
    string? NotEligibleReason,
    DateTimeOffset SignedOffAt)
{
    /// <summary>The rating to work with (G34, B162; additive): the newest approved calibration, else <see cref="FinalRating"/>, which stays the review's own. The suggestion is read at it (R-3872).</summary>
    public string RatingInForce { get; init; } = FinalRating;
}

/// <summary>
/// The outcomes of signed-off reviews as the increment and promotion proposals of S1.44 read them (slice S1.49b, PRF-09; D-10: modules talk through contracts and events). In process; the caller's
/// permission <see cref="ReviewPermissions.ReadOutcomes"/> and data scope decide. Names are stable.
/// </summary>
public interface IReviewOutcomes
{
    /// <summary>Every signed-off participant of a cycle with the suggestion and eligibility; empty when the caller may not read them.</summary>
    Task<IReadOnlyList<ReviewOutcome>> ForCycleAsync(Guid cycleId, CancellationToken cancellationToken);

    /// <summary>The signed-off reviews of one employment, newest first.</summary>
    Task<IReadOnlyList<ReviewOutcome>> ForEmploymentAsync(Guid employmentId, CancellationToken cancellationToken);
}
