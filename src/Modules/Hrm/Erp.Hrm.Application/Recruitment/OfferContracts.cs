using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One line of an offer as the offer owner types it: a pay component code and an amount (no tax, no contribution, no salary-structure lookup; REC-10, finding 7).</summary>
public sealed record OfferLineWrite(string? ComponentCode, decimal? Amount, string? CurrencyCode, string? Note);

/// <summary>
/// An offer as the recruiter writes it (create and change of a draft). <see cref="ApplicationId"/> is used on create only. <see cref="ExpiresOn"/> is the last day it can be accepted, a day of the
/// company's calendar (R-3532); <see cref="ExpiresAt"/>, an exact moment, comes before it.
/// </summary>
public sealed record OfferWrite(
    Guid? ApplicationId,
    string? JobTitle,
    DateOnly? StartDate,
    DateTimeOffset? ExpiresAt,
    string? TermsTemplateCode,
    string? Language,
    IReadOnlyList<OfferLineWrite>? Lines,
    long? RowVersion,
    DateOnly? ExpiresOn = null);

public sealed record OfferQuery(Guid? ApplicationId, string? Status, int Page, int PageSize);

/// <summary>A decision on an offer that needs only its row version and, for some, a reason (withdraw).</summary>
public sealed record OfferAction(long? RowVersion, string? Reason);

/// <summary>
/// Offers (slice S1.66 Build items 16, 17 and 18; FR-HRM-REC-10, -11; FR-XM-05, FR-XM-32): draft, change a draft, send for approval (document type <c>hrm.offer</c>), send
/// the approved offer to the candidate on a secure link, withdraw, a new version from an offer that was sent or ended, the company's countersignature of an acceptance, and the hire
/// of an accepted offer through the existing hire and compensation services.
/// </summary>
public interface IOfferService
{
    Task<PeopleResult> ListAsync(OfferQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>What an offer for this application may be made of: the company's pay items that are paid, by code and name, and its currency; no amount (G15, R-3533).</summary>
    Task<PeopleResult> PayItemsAsync(Guid applicationId, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(OfferWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, OfferWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    Task<PeopleResult> SendAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    Task<PeopleResult> WithdrawAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    /// <summary>Sends a sent offer a new link (the old one stops working and the count of wrong codes starts again); S1.66d, review S1.66c L2.</summary>
    Task<PeopleResult> ResendAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    /// <summary>A new draft version copied from an offer that was sent, declined, expired, rejected or approved (the earlier one is kept, then marked superseded when the new one is sent for approval).</summary>
    Task<PeopleResult> NewVersionAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    Task<PeopleResult> CountersignAsync(Guid id, OfferAction action, CancellationToken cancellationToken);

    /// <summary>The hire form of an accepted, countersigned offer, prefilled from the candidate's profile, the posting and the offer (nothing is written). <paramref name="employmentId"/>: the employee HR named for an offer whose application does not (R-3576).</summary>
    Task<PeopleResult> HirePrefillAsync(Guid id, Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> HireAsync(Guid id, OfferHire hire, CancellationToken cancellationToken);

    /// <summary>Tries the compensation step of a hire again when it failed or is missing (the hire itself stands).</summary>
    Task<PeopleResult> CompensationAsync(Guid id, OfferHire hire, CancellationToken cancellationToken);
}

/// <summary>The hire of an accepted offer: the complete hire form the recruiter confirmed (the company, joining date and title are taken from the offer and the posting, whatever the form says) and the compensation structure to assign.
/// <paramref name="Move"/> is needed when the candidate works here already: the offer is then carried out as a change of the employment they have (G15, R-3531, FR-XM-28).
/// <paramref name="PayFrom"/>: the day the pay of the offer starts when a later salary change is recorded already (R-3574); otherwise it is the offer's first day.</summary>
public sealed record OfferHire(HireRequest? Hire, Guid? StructureId, string? ReasonCode, long? RowVersion, OfferMove? Move = null, DateOnly? PayFrom = null);

/// <summary>How the move of an own employee is recorded: <c>transfer</c> or <c>promotion</c> with a reason of that kind; the date, department, title and grade are the offer's and the request's.
/// The position and the grade that neither the request nor the form names are emptied, and the place of work when the department changes: they belong to the job that ends (R-3573). <paramref name="EmploymentId"/> names the employee when the application does
/// not, because they applied on the careers page (R-3576).</summary>
public sealed record OfferMove(string? Kind, string? ReasonCode, Guid? EmploymentId = null);

/// <summary>The candidate's answer on the secure link: <c>accept</c> or <c>decline</c>, the one-time code from the e-mail, and for an acceptance the typed words of consent.</summary>
public sealed record OfferDecisionRequest(string? Decision, string? Code, string? Reason, string? Consent, string? Website);

/// <summary>Asks to read the terms and amounts of an offer: the one-time code from the e-mail (S1.66d, R-1314: the link alone shows no amount).</summary>
public sealed record OfferReadRequest(string? Code, string? Website);

/// <summary>Asks for the one-time code of an offer link (the code goes to the candidate's own address on file, never to one the caller names).</summary>
public sealed record OfferCodeRequest(string? Website);

/// <summary>
/// The public offer page (slice S1.66 Build item 17; D-02): the offer is found by its single-use link only, the answer is the same for an unknown, replaced or ended link, and nothing
/// accepts a tenant, company or user id. Acceptance needs the link and a one-time code sent to the candidate's verified e-mail address.
/// </summary>
public interface IOfferPublicService
{
    Task<CareersResult> ViewAsync(CareersCaller caller, string token, CancellationToken cancellationToken);

    Task<CareersResult> CodeAsync(CareersCaller caller, string token, OfferCodeRequest request, CancellationToken cancellationToken);

    /// <summary>The terms and amounts of the offer, behind the one-time code; the code is checked (and counted) but not spent, the answer spends it.</summary>
    Task<CareersResult> ReadAsync(CareersCaller caller, string token, OfferReadRequest request, CancellationToken cancellationToken);

    Task<CareersResult> DecideAsync(CareersCaller caller, string token, OfferDecisionRequest request, CancellationToken cancellationToken);
}

/// <summary>A talent pool as a recruiter writes it.</summary>
public sealed record TalentPoolWrite(Guid? CompanyId, string? Code, string? Name, long? RowVersion);

public sealed record PoolMemberWrite(Guid? CandidateId, DateOnly? ReviewAt, string? Note);

public sealed record PoolSearch(Guid? PoolId, string? Skill, string? Role, string? Location, int Page, int PageSize);

/// <summary>Talent pools (FR-HRM-REC-12, BR-12): pools, members who agreed to be kept, and a search by skills, past roles and location within the caller's scope.</summary>
public interface ITalentPoolService
{
    Task<PeopleResult> PoolsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(TalentPoolWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> MembersAsync(Guid poolId, PoolSearch search, CancellationToken cancellationToken);

    Task<PeopleResult> AddAsync(Guid poolId, PoolMemberWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveAsync(Guid poolId, Guid candidateId, OfferAction action, CancellationToken cancellationToken);

    Task<PeopleResult> SearchAsync(PoolSearch search, CancellationToken cancellationToken);
}

/// <summary>What one retention run did: candidates anonymised (of those due), files destroyed, files kept on legal hold, members removed.</summary>
public sealed record RetentionOutcome(int Candidates, int FilesDestroyed, int FilesHeld, int MembersRemoved, int Due = 0);

/// <summary>Retention and erasure of candidate data (slice S1.66 Build item 20; BR-12): the daily run, and the erasure of one candidate on request.</summary>
public interface ICandidateRetention
{
    /// <summary>Anonymises every candidate past retention without a talent-pool consent in force; returns what it did.</summary>
    Task<RetentionOutcome> RunAsync(CancellationToken cancellationToken);

    /// <summary>Erases one candidate on their own request or a privacy officer's (refused while an offer is open or accepted and not yet hired).</summary>
    Task<PeopleResult> EraseAsync(Guid candidateId, string reason, CancellationToken cancellationToken);
}

/// <summary>What became of the pay of an offer that was carried out (R-3572, R-3574); the pages have a text for each word (<c>WebWordTests</c>).</summary>
public static class OfferPayStates
{
    /// <summary>The offer names no pay.</summary>
    public const string None = "none";

    /// <summary>The pay of this very offer was given.</summary>
    public const string Assigned = "assigned";

    /// <summary>Its request waits for a payroll manager.</summary>
    public const string WaitingForApproval = "waiting_for_approval";

    /// <summary>Its request waits, and before it the promotion or transfer it goes with.</summary>
    public const string WaitingForMove = "waiting_for_move";

    /// <summary>The promotion or transfer did not happen, so there is no pay for it.</summary>
    public const string MoveRefused = "move_refused";

    /// <summary>It is missing, and another salary change of a later day stands in the way: it needs a later day.</summary>
    public const string LaterPay = "later_pay";

    /// <summary>It is missing: the request was refused or could not be made.</summary>
    public const string Failed = "failed";
}

/// <summary>What became of the promotion or transfer an own employee's offer was carried out as (R-3572).</summary>
public static class OfferMoveStates
{
    public const string Waiting = "waiting";
    public const string Done = "done";

    /// <summary>Refused, sent back or withdrawn.</summary>
    public const string Refused = "refused";
}
