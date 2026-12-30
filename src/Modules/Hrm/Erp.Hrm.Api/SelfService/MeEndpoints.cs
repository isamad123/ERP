using Erp.Hrm.Contracts.SelfService;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Api.People;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts;
using Erp.Kernel.Contracts.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.SelfService;

/// <summary>
/// The employee portal endpoints of slice S1.26a (FR-HRM-SSP-01, -12, FR-HRM-EMP-08, GHR-09, GHR-12; one set of services for every client). Under <c>/api/hrm/me</c> the employment is
/// the caller's own, found from the token; an <c>employmentId</c> only chooses among the caller's own employments. A request is made by the person it is for, so the acting user
/// and the person are the same and nobody approves their own request (FR-XM-32). HR's queue of requests that are not letters is under <c>/api/hrm/service-requests</c>.
/// </summary>
public static class MeEndpoints
{
    private static readonly EntitlementMetadata Core = new("hrm.core", "hrm");

    public static IEndpointRouteBuilder MapHrmMeEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Reads of the caller's own record; the section permissions below decide what each part shows.
        Tag(app.MapGet("/api/hrm/me/employments", async (IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.EmploymentsAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");
        Tag(app.MapGet("/api/hrm/me/profile", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ProfileAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.persons", "hrm.persons.read");
        // S1.68c (R-1110, R-1113): the phone's profile in one answer, and the person's own payment accounts (masked; the full value needs the phone's fresh proof and is access-logged).
        Tag(app.MapGet("/api/hrm/me/profile/summary", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ProfileSummaryAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.persons", "hrm.persons.read");
        Tag(app.MapGet("/api/hrm/me/bank-accounts", async (Guid? employmentId, IEmployeeBankAccountService s, CancellationToken ct) => PersonEndpoints.Answer(await s.OwnAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.employee_bank_accounts", "hrm.persons.read");
        Tag(app.MapGet("/api/hrm/me/bank-accounts/{id:guid}/reveal", async (Guid id, IEmployeeBankAccountService s, CancellationToken ct) => PersonEndpoints.Answer(await s.RevealOwnAsync(id, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.BankAccountReveal),
            "record_action", "hrm.employee_bank_accounts", "hrm.persons.read");
        // G4 (R-3620, FR-HRM-MOB-62): the person asks for a change of their own payment accounts, which always waits for a second person. A phone proves the password first, as for the full number.
        Tag(app.MapPost("/api/hrm/me/bank-accounts/requests", async (OwnBankAccountsRequest body, IEmployeeBankAccountService s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestOwnAsync(body, ct).ConfigureAwait(false))).RequireDeviceGate(DeviceGate.BankAccountReveal),
            "create", "hrm.employee_bank_accounts", SelfServicePermissions.ChangeCreate);
        Tag(app.MapPost("/api/hrm/me/bank-accounts/requests/{id:guid}/withdraw", async (Guid id, IEmployeeBankAccountService s, CancellationToken ct) => PersonEndpoints.Answer(await s.WithdrawOwnAsync(id, ct).ConfigureAwait(false))),
            "record_action", "hrm.employee_bank_accounts", SelfServicePermissions.ChangeCreate);
        Tag(app.MapGet("/api/hrm/me/home", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.HomeAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");

        // G14 (FR-HRM-SSP-02, R-378): the birthdays of one's own team and unit, day and month only.
        Tag(app.MapGet("/api/hrm/me/birthdays", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.BirthdaysAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");

        // G14 (FR-HRM-SSP-08, R-379): whether the person's own pages show the Hijri date beside the ordinary one.
        Tag(app.MapGet("/api/hrm/me/date-display", async (IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.DateDisplayAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");

        // S1.71a (MUX-11, finding 6): the phone's global search; every source applies its own permission, scope and licence.
        Tag(app.MapGet("/api/hrm/me/search", async (string? q, IMeSearch s, CancellationToken ct) => PersonEndpoints.Answer(await s.SearchAsync(q, ct).ConfigureAwait(false))),
            "catalog", "hrm.employments", "hrm.employments.read");

        // Change requests (EMP-08, SSP-12): the rules, my requests, ask. Withdrawing a waiting one is the kernel's /api/wf/instances/{id}/withdraw.
        Tag(app.MapGet("/api/hrm/me/change-rules", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ChangeRulesAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.change_requests", "hrm.change_requests.read");
        Tag(app.MapGet("/api/hrm/me/change-requests", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ChangeRequestsAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.change_requests", "hrm.change_requests.read");
        Tag(app.MapPost("/api/hrm/me/change-requests", async (ChangeRequestInput body, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestChangeAsync(body, ct).ConfigureAwait(false))),
            "create", "hrm.change_requests", SelfServicePermissions.ChangeCreate);

        Tag(app.MapPut("/api/hrm/me/change-requests/{id:guid}", async (Guid id, ChangeResubmitInput body, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ResubmitChangeAsync(id, body, ct).ConfigureAwait(false))),
            "record_action", "hrm.change_requests", SelfServicePermissions.ChangeCreate);

        // Service requests (SSP-12, DOC-07).
        Tag(app.MapGet("/api/hrm/me/service-kinds", async (IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ServiceKindsAsync(ct).ConfigureAwait(false))),
            "catalog", "hrm.service_requests", "hrm.service_requests.read");
        Tag(app.MapGet("/api/hrm/me/service-requests", async (Guid? employmentId, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ServiceRequestsAsync(employmentId, ct).ConfigureAwait(false))),
            "catalog", "hrm.service_requests", "hrm.service_requests.read");
        Tag(app.MapPost("/api/hrm/me/service-requests", async (ServiceRequestInput body, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.RequestServiceAsync(body, ct).ConfigureAwait(false))).WithMetadata(new MobileCommandMetadata("hrm.service.request")), // S1.71a: a phone may queue it
            "create", "hrm.service_requests", SelfServicePermissions.ServiceCreate);
        Tag(app.MapPost("/api/hrm/me/service-requests/{id:guid}/cancel", async (Guid id, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.CancelServiceAsync(id, ct).ConfigureAwait(false))),
            "record_action", "hrm.service_requests", SelfServicePermissions.ServiceCancel);

        // HR's queue of requests that are not letters.
        Tag(app.MapGet("/api/hrm/service-requests/queue", async (string? status, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.ServiceQueueAsync(status, ct).ConfigureAwait(false))),
            "catalog", "hrm.service_requests", SelfServicePermissions.ServiceHandle);
        Tag(app.MapPost("/api/hrm/service-requests/{id:guid}/status", async (Guid id, ServiceStatusInput body, IMeService s, CancellationToken ct) => PersonEndpoints.Answer(await s.HandleServiceAsync(id, body, ct).ConfigureAwait(false))),
            "record_action", "hrm.service_requests", SelfServicePermissions.ServiceHandle);
        return app;
    }

    private static void Tag(RouteHandlerBuilder endpoint, string kind, string resource, string permission) =>
        endpoint.WithTags(resource).WithMetadata(new HrmEndpointMetadata(kind, resource, permission), Core);
}
