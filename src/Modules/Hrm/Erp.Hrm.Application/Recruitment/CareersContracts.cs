using System.Text.Json;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>
/// The answer of the public careers service (slice S1.66 Build items 3 to 5): an HTTP status, a body or a localization key, the seconds to wait after a 429, and
/// whether a shared cache may keep it (only the published posting list and a posting, never anything about a candidate).
/// </summary>
public sealed record CareersResult(int Status, object? Body = null, string? Error = null, int? RetryAfter = null, bool Cacheable = false, IReadOnlyDictionary<string, string[]>? Fields = null)
{
    /// <summary>The one answer for an unknown, closed, internal or malformed posting and for a careers page that is not open (uniform, finding 3).</summary>
    public static CareersResult NotFound { get; } = new(404, Error: "errors.data.not_found");

    /// <summary>The one answer of a request that may have done something: an e-mail code asked for, a form a bot filled, an application stored.</summary>
    public static CareersResult Received { get; } = new(202, Body: new { received = true });

    public static CareersResult Invalid(string key, IReadOnlyDictionary<string, string[]>? fields = null) => new(400, Error: key, Fields: fields);
}

/// <summary>The language the caller reads (en or ur) and the client address (after the trusted proxies), never anything else from the request.</summary>
public sealed record CareersCaller(string? Address, string Language);

public sealed record CareersQuery(string? Search, Guid? LocationId, Guid? DepartmentId, string? EmploymentType, int Page, int PageSize);

/// <summary>Asks for an e-mail code: to apply to the posting named by <see cref="For"/> (its public id) or to sign in (<c>account</c>).</summary>
public sealed record CodeRequest(string? Email, string? Purpose, string? For, string? FormToken, string? Website);

/// <summary>The fields of an application form (multipart part <c>data</c>, JSON).</summary>
public sealed record ApplyData(
    string? FirstName,
    string? LastName,
    string? Email,
    string? Phone,
    string? City,
    string? NationalIdKind,
    string? NationalId,
    CandidateProfileData? Profile,
    IReadOnlyDictionary<string, JsonElement>? Answers,
    bool? ConsentProcess,
    bool? ConsentPool,
    string? NoticeVersion,
    string? Code,
    string? FormToken,
    string? Website);

/// <summary>What a candidate types about themself: short lists of education, experience and skills.</summary>
public sealed record CandidateProfileData(IReadOnlyList<string>? Education, IReadOnlyList<string>? Experience, IReadOnlyList<string>? Skills);

/// <summary>A file sent with an application: the form field (<c>resume</c> or <c>file_&lt;question id&gt;</c>), its name and bytes.</summary>
public sealed record CareerFile(string Field, string FileName, byte[] Content);

public sealed record SignInRequest(string? Email, string? Code, string? FormToken, string? Website);

/// <summary>A candidate gives or withdraws talent-pool consent under the notice version they saw.</summary>
public sealed record PoolConsentRequest(string? Action, string? NoticeVersion);

/// <summary>A candidate gives or withdraws consent to reference checks (slice S1.66c, R-1176) under the notice version they saw.</summary>
public sealed record ReferenceConsentRequest(string? Action, string? NoticeVersion);

/// <summary>A candidate's request to have their data erased (slice S1.66c): the typed word of confirmation.</summary>
public sealed record ErasureRequest(string? Confirm);

/// <summary>
/// The public careers service (FR-HRM-REC-03, BR-12; D-02: the customer is the one the host name resolved, never anything the candidate sends). Every call goes
/// through the gate (open, rate windows) first; nothing here accepts a tenant, company or user id.
/// </summary>
public interface ICareersService
{
    Task<CareersResult> SiteAsync(CareersCaller caller, CancellationToken cancellationToken);

    Task<CareersResult> PostingsAsync(CareersCaller caller, CareersQuery query, CancellationToken cancellationToken);

    Task<CareersResult> PostingAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken);

    /// <summary>The feed of the published postings for a job board (slice S1.66d item 24): the public ones only, in the format asked (json or xml), the addresses built on <paramref name="baseAddress"/>.</summary>
    Task<CareersResult> FeedAsync(CareersCaller caller, string? format, string baseAddress, CancellationToken cancellationToken);

    Task<CareersResult> FormAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken);

    Task<CareersResult> SendCodeAsync(CareersCaller caller, CodeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Checks an application before its body is read (review S1.66 M2): the switch, the call limits and that the posting takes applications; on success gives the
    /// largest file and the largest body the customer's upload limit allows, and <see cref="ApplyAsync"/> of the same request does not count the call again.
    /// </summary>
    Task<(CareersResult? Refusal, long MaxFileBytes, long MaxBodyBytes)> AdmitApplicationAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken);

    Task<CareersResult> ApplyAsync(CareersCaller caller, string publicId, ApplyData? data, IReadOnlyList<CareerFile> files, CancellationToken cancellationToken);

    Task<CareersResult> SignInAsync(CareersCaller caller, SignInRequest request, CancellationToken cancellationToken);

    Task<CareersResult> MeAsync(CareersCaller caller, string? session, CancellationToken cancellationToken);

    Task<CareersResult> WithdrawAsync(CareersCaller caller, string? session, Guid applicationId, CancellationToken cancellationToken);

    Task<CareersResult> ConsentAsync(CareersCaller caller, string? session, PoolConsentRequest request, CancellationToken cancellationToken);

    Task<CareersResult> SignOutAsync(CareersCaller caller, string? session, CancellationToken cancellationToken);

    /// <summary>Slice S1.66c (R-1176): the candidate agrees to, or withdraws, reference checks; a check cannot start without a given consent (a database rule).</summary>
    Task<CareersResult> ReferenceConsentAsync(CareersCaller caller, string? session, ReferenceConsentRequest request, CancellationToken cancellationToken);

    /// <summary>Slice S1.66c (BR-12, S1.53a): a copy of everything the careers service holds about the signed-in candidate.</summary>
    Task<CareersResult> ExportAsync(CareersCaller caller, string? session, CancellationToken cancellationToken);

    /// <summary>Slice S1.66c (BR-12): erases the signed-in candidate's data on their own request, refused while an offer is open or accepted and not yet hired, or after a hire.</summary>
    Task<CareersResult> EraseAsync(CareersCaller caller, string? session, ErasureRequest request, CancellationToken cancellationToken);
}
