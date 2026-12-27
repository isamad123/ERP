using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Privacy;

/// <summary>
/// A privacy request registered by HR (slice S1.53a Build items 1 and 3): <c>access</c> (a copy of everything held, delivered through the vault) or <c>erasure</c> (the
/// categories named, every category when none). <paramref name="ReceivedOn"/> is the day the person asked; <paramref name="Language"/> the language of the summary (en, ur).
/// </summary>
public sealed record PrivacyRequestInput(string? Kind, Guid? PersonId, DateOnly? ReceivedOn, string? Reason, IReadOnlyList<string>? Categories, string? Language = null);

/// <summary>The employee's own request for a portable copy of their data (slice S1.73a, FR-HRM-EMP-19, R-958): why, and the language of the PDF summary.</summary>
public sealed record OwnDataExportInput(string? Reason, string? Language = null);

/// <summary>What an erasure of the named categories of a person would do now.</summary>
public sealed record PrivacyPreviewInput(Guid? PersonId, IReadOnlyList<string>? Categories);

/// <summary>The privacy tools (GHR-05, FR-HRM-PRV-04, PRV-10): HR registers a request, a second person approves it (FR-XM-32), and an approved request is completed.</summary>
public interface IPrivacyService
{
    /// <summary>The data categories of every module with their action, keep reason and retention period (with its warnings) for a company.</summary>
    Task<PeopleResult> CategoriesAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>The plan of an erasure of a person now: for each category allowed, refused (with the reason and the retention end) or kept.</summary>
    Task<PeopleResult> PreviewAsync(PrivacyPreviewInput input, CancellationToken cancellationToken);

    /// <summary>Registers a request and starts its approval route (<c>hrm.privacy_request</c> or <c>hrm.erasure_approval</c>).</summary>
    Task<PeopleResult> CreateAsync(PrivacyRequestInput input, CancellationToken cancellationToken);

    /// <summary>FR-HRM-EMP-19: the signed-in employee asks for a copy of their own data (an access request of every category); HR approves and completes it as for any access request.</summary>
    Task<PeopleResult> CreateOwnAsync(OwnDataExportInput input, CancellationToken cancellationToken);

    /// <summary>The signed-in person's own requests for a copy, newest first, with the files of a copy that is still there (slice S1.89 part b, R-2716; FR-HRM-EMP-19).</summary>
    Task<PeopleResult> OwnRequestsAsync(CancellationToken cancellationToken);

    /// <summary>Completes an approved request: an access request's copy is made and put in the vault; an erasure is applied as far as it is still allowed.</summary>
    Task<PeopleResult> CompleteAsync(Guid id, CancellationToken cancellationToken);
}
