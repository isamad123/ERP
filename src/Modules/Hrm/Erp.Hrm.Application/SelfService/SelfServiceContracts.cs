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
}

/// <summary>Permissions of the portal's hand-written actions (the generated writes of both request tables are closed).</summary>
public static class SelfServicePermissions
{
    public const string ChangeCreate = "hrm.change_requests.create";
    public const string ChangeCancel = "hrm.change_requests.cancel";
    public const string ServiceCreate = "hrm.service_requests.create";
    public const string ServiceCancel = "hrm.service_requests.cancel";

    /// <summary>HR works the queue of requests that are not letters: takes one up, fulfils or rejects it.</summary>
    public const string ServiceHandle = "hrm.service_requests.handle";

    public static IReadOnlyList<string> HandWritten { get; } = [ChangeCreate, ChangeCancel, ServiceCreate, ServiceCancel, ServiceHandle];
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
}

/// <summary>A change an employee asks for (FR-HRM-EMP-08): the kind, the row it changes (none = add) and the proposed values.</summary>
public sealed record ChangeRequestInput(string? Kind, Guid? EntityId, JsonElement? Proposed, Guid? EmploymentId);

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

    Task<PeopleResult> ChangeRulesAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> ChangeRequestsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestChangeAsync(ChangeRequestInput input, CancellationToken cancellationToken);

    // Withdrawing a waiting or returned change is the kernel's POST /api/wf/instances/{id}/withdraw, whose end the change handler records; a returned one is asked again as a new request.

    Task<PeopleResult> ServiceKindsAsync(CancellationToken cancellationToken);

    Task<PeopleResult> ServiceRequestsAsync(Guid? employmentId, CancellationToken cancellationToken);

    Task<PeopleResult> RequestServiceAsync(ServiceRequestInput input, CancellationToken cancellationToken);

    Task<PeopleResult> CancelServiceAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>HR's queue of requests that are not letters, and HR's moves on one.</summary>
    Task<PeopleResult> ServiceQueueAsync(string? status, CancellationToken cancellationToken);

    Task<PeopleResult> HandleServiceAsync(Guid id, ServiceStatusInput input, CancellationToken cancellationToken);
}
