using Erp.Kernel.Contracts.Documents;
using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.SelfService;

/// <summary>Names of the employee portal (slice S1.26a; FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08, FR-XM-32).</summary>
public static class SelfServiceNames
{
    public const string ChangeDocumentType = "hrm.change_request";
    public const string ChangeDecided = "hrm.change_request.decided";
    public const string ServiceUpdated = "hrm.service_request.updated";
    public const string ServiceKindsList = "hrm.service_kinds";
    public const string ChangeableFieldsSetting = "hrm.ssp.changeable_fields";
    public const string NumberType = "hrm.service_request_no";
    public const string PhotoRequiresApprovalSetting = "hrm.ssp.photo_requires_approval";

    /// <summary>The file owners of a change of personal data and of an HR request (G14).</summary>
    public const string BirthdaysSetting = "hrm.ssp.birthdays_enabled";
    public const string HijriDatesSetting = "hrm.ssp.hijri_dates";

    public const string ChangeFiles = "hrm.change_requests";
    public const string ServiceFiles = "hrm.service_requests";
}

/// <summary>The profile photo's file owner (slice S1.68c, R-1111): the file is uploaded to the person's own record first, then a change request of kind <c>photo</c> names it.</summary>
public static class PersonPhotoNames
{
    public const string OwnerType = "hrm.person_photos";

    /// <summary>The image types a profile photo may have.</summary>
    public static IReadOnlyList<string> ImageTypes { get; } = ["image/jpeg", "image/png"];

    /// <summary>What stops a file of this owner from being the person's photo, or null. <paramref name="file"/> is null when it is not one of the person's photo files.</summary>
    public static string? ProblemOf(RecordFileInfo? file) => file is null ? SelfServiceErrors.PhotoFileMissing
        : file.Status is FileStatuses.Infected or FileStatuses.Quarantined ? SelfServiceErrors.PhotoFileRefused
        : ImageTypes.Contains(file.ContentType, StringComparer.OrdinalIgnoreCase) ? null : SelfServiceErrors.PhotoNotImage;
}

/// <summary>Error keys of the portal.</summary>
public static class SelfServiceErrors
{
    public const string NoEmployment = "errors.hrm.me.no_employment";
    public const string KindNotAllowed = "errors.hrm.ssp.kind_not_allowed";
    public const string KindUnknown = "errors.hrm.ssp.kind_unknown";
    public const string ProposedInvalid = "errors.hrm.ssp.proposed_invalid";
    public const string NotPending = "errors.hrm.ssp.not_pending";
    public const string NotReturned = "errors.hrm.ssp.not_returned";
    public const string RowGone = "errors.hrm.ssp.row_gone";
    public const string ServiceKindUnknown = "errors.hrm.ssp.service_kind_unknown";
    public const string ServiceStatusInvalid = "errors.hrm.ssp.service_status_invalid";
    public const string ReasonRequired = "errors.hrm.ssp.reason_required";
    public const string AddressSameStart = "errors.hrm.address.same_start";
    public const string OwnRequest = "errors.hrm.ssp.own_request";
    public const string PhotoFileMissing = "errors.hrm.ssp.photo_file_missing";
    public const string PhotoFileRefused = "errors.hrm.ssp.photo_file_refused";
    public const string PhotoNotImage = "errors.hrm.ssp.photo_not_image";
}

/// <summary>A change an employee asks for (FR-HRM-EMP-08): the kind, the row it changes (none = add) and the proposed values.</summary>
public sealed record ChangeRequestInput(string? Kind, Guid? EntityId, JsonElement? Proposed, Guid? EmploymentId);

/// <summary>A sent-back change, corrected (G14, B118).</summary>
public sealed record ChangeResubmitInput(JsonElement? Proposed, long? RowVersion);

/// <summary>A service request (FR-HRM-SSP-12): a kind of the option list <c>hrm.service_kinds</c> and a note.</summary>
public sealed record ServiceRequestInput(string? Kind, string? Note, string? Language, Guid? EmploymentId);

/// <summary>HR's move of a request that is not a letter.</summary>
public sealed record ServiceStatusInput(string? Status, string? Reason, long? RowVersion);

/// <summary>
/// The employee portal services (slice S1.26a). Every member resolves the employment from the signed-in user's link and never from
/// request input (an <c>employmentId</c> only picks among the caller's own employments); the same services serve any later mobile client (GHR-09, SSP-09).
/// </summary>
public interface IMeService
{
    Task<PeopleResult> EmploymentsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> ProfileAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> HomeAsync(Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>The phone's profile in one answer: job, qualifications and the photo (slice S1.68c, R-1110).</summary>
    Task<PeopleResult> ProfileSummaryAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeRulesAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeRequestsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestChangeAsync(ChangeRequestInput input, CancellationToken cancellationToken);

    /// <summary>Colleagues' birthdays, day and month (FR-HRM-SSP-02).</summary>
    Task<PeopleResult> BirthdaysAsync(Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>The person's own date display (FR-HRM-SSP-08).</summary>
    Task<PeopleResult> DateDisplayAsync(CancellationToken cancellationToken);

    /// <summary>Corrects a sent-back change and sends it again; only the person who asked (FR-HRM-SSP-12).</summary>
    Task<PeopleResult> ResubmitChangeAsync(Guid id, ChangeResubmitInput input, CancellationToken cancellationToken);

    // Withdrawing a waiting or returned change is the kernel's POST /api/wf/instances/{id}/withdraw, whose end the change handler records; a returned one is asked again as a new request.

    Task<PeopleResult> ServiceKindsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> ServiceRequestsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestServiceAsync(ServiceRequestInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelServiceAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>HR's queue of requests that are not letters, and HR's moves on one.</summary>
    Task<PeopleResult> ServiceQueueAsync(string? status, CancellationToken cancellationToken);

    Task<PeopleResult> HandleServiceAsync(Guid id, ServiceStatusInput input, CancellationToken cancellationToken);
}
