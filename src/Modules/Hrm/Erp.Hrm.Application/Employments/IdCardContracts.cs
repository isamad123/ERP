using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Employments;

/// <summary>Issue an ID card for an employment (slice S1.73a, FR-HRM-EMP-14). The end date and language are optional: with no end date the setting decides.</summary>
public sealed class IdCardIssueRequest
{
    /// <summary>The last valid day (default: the setting's months from today, or none when the setting is 0).</summary>
    public DateOnly? ValidTo { get; init; }

    /// <summary><c>en</c> or <c>ur</c> (default: English).</summary>
    public string? Language { get; init; }
}

/// <summary>Replace the card in force with a new one (a worn or damaged card): the old one becomes <c>replaced</c> in the same step.</summary>
public sealed class IdCardReplaceRequest
{
    public DateOnly? ValidTo { get; init; }

    public string? Language { get; init; }

    /// <summary>Why it is replaced (kept on the old card).</summary>
    public string? Reason { get; init; }
}

/// <summary>End the card in force without a replacement: <c>lost</c> or <c>revoked</c>, with the reason.</summary>
public sealed class IdCardEndRequest
{
    public string? Status { get; init; }

    public string? Reason { get; init; }
}

/// <summary>The ID card services (slice S1.73a instalment 2, FR-HRM-EMP-14, R-957). Reads of the rows stay the generated <c>/api/hrm/id-cards</c>.</summary>
public interface IIdCardService
{
    Task<PeopleResult> IssueAsync(Guid employmentId, IdCardIssueRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> ReplaceAsync(Guid cardId, IdCardReplaceRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> EndAsync(Guid cardId, IdCardEndRequest request, CancellationToken cancellationToken);

    /// <summary>The card's PDF as a file (the access to the file is the card's access, every download of a sensitive file is logged).</summary>
    Task<PeopleResult> FileAsync(Guid cardId, CancellationToken cancellationToken);
}

/// <summary>
/// The anonymous verify of a card (R-957): the answer is one of <see cref="IdCardRules.Valid"/>, <c>revoked</c>, <see cref="IdCardRules.Expired"/> or
/// <see cref="IdCardRules.NotFound"/> and carries no name, number, photo, company or date. <see cref="IdCardVerifyResult.RetryAfter"/> is set when the call limit is reached.
/// </summary>
public interface IIdCardVerifier
{
    Task<IdCardVerifyResult> VerifyAsync(string? caller, string? reference, CancellationToken cancellationToken);
}

/// <summary>The verify answer: the HTTP status (200, 404 when the page is closed, 429 over the limit), the word and the seconds to wait.</summary>
public sealed record IdCardVerifyResult(int Status, string? Answer = null, int? RetryAfter = null);
