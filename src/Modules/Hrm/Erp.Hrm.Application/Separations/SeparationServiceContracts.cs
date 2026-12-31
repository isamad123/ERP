using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Separations;

namespace Erp.Hrm.Application.Separations;

/// <summary>Separations (slice S1.25b Build items 4 to 7; FR-HRM-ONB-03, -06, -13, -14). Every answer is a <see cref="PeopleResult"/> the endpoints turn into HTTP.</summary>
public interface ISeparationService
{
    /// <summary>The separations the caller may see by the data scope of their grant (or, with <c>Mine</c>, their own); <c>Alumni</c> lists the completed ones.</summary>
    Task<PeopleResult> ListAsync(SeparationQuery query, CancellationToken cancellationToken);

    /// <summary>One separation with the open items and proposed letters; an employee sees only their own, without the open items of others.</summary>
    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The caller's own current or last separation (the status page under "Me").</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    /// <summary>The employee submits a resignation, or HR records an exit (a kind other than resignation, or a resignation for another employment).</summary>
    Task<PeopleResult> SubmitAsync(SeparationRequest request, CancellationToken cancellationToken);

    /// <summary>Asks to withdraw an accepted separation before its last working day; a second person approves (Q10).</summary>
    Task<PeopleResult> ReverseAsync(Guid id, SeparationDecision request, CancellationToken cancellationToken);

    /// <summary>HR records the exit reason, rehire eligibility and note, and may waive the notice shortfall with a reason.</summary>
    Task<PeopleResult> ExitDataAsync(Guid id, ExitDataWrite request, CancellationToken cancellationToken);

    /// <summary>What is still open for one employment (the clearance contract's answer), for those who may read the employment's separations.</summary>
    Task<PeopleResult> ClearanceAsync(Guid employmentId, CancellationToken cancellationToken);

    /// <summary>The exit kinds and the exit reasons (an option list) for the forms.</summary>
    Task<PeopleResult> CatalogueAsync(CancellationToken cancellationToken);

    /// <summary>HR ends the limited sign-in of the person who left at once (gap part G24, R-3864): the user is disabled, every session with it.</summary>
    Task<PeopleResult> EndSignInAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>HR drafts one of the proposed letters of the separation through the letter service.</summary>
    Task<PeopleResult> DraftLetterAsync(Guid id, string letterType, CancellationToken cancellationToken);
}

/// <summary>The probation outcome (slice S1.25b Build item 8; FR-HRM-ONB-12, ruling Q8).</summary>
public interface IProbationReviewService
{
    Task<PeopleResult> ListAsync(ProbationQuery query, CancellationToken cancellationToken);

    /// <summary>The manager (or HR) proposes confirm, extend or not confirm; HR signs off through the workflow.</summary>
    Task<PeopleResult> ProposeAsync(Guid probationId, ProbationProposal request, CancellationToken cancellationToken);

    /// <summary>How far the form of this review is (G30, FR-HRM-ONB-12); no answer and no mark.</summary>
    Task<PeopleResult> FormAsync(Guid probationId, CancellationToken cancellationToken);

    /// <summary>Starts the form the probation policy names for this review, or answers the one already begun (G30). <paramref name="anew"/>: HR begins a form of its own in place of somebody else's draft (R-3703).</summary>
    Task<PeopleResult> StartFormAsync(Guid probationId, bool anew, CancellationToken cancellationToken);
}
