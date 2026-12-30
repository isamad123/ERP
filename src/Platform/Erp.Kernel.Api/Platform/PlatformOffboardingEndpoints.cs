using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

/// <summary>
/// A customer who leaves (slice G19, R-3372 to R-3379; FR-ADM-PLT-11, FR-KRN-TEN-10): where they stand, asking for the closing and for the deletion, the vendor's record of the copy, starting an approved
/// deletion, the certificate; and the move of a customer to another database server. Approvals are on the requests page; a refusal names every condition that is not met (<c>errors</c>).
/// </summary>
public static partial class PlatformEndpoints
{
    private static void MapOffboardingEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.TenantsRead;
        const string Lifecycle = PlatformPermissions.TenantsLifecycle;
        const string Delete = PlatformPermissions.TenantsDelete;
        Signed(api.MapGet("/customers/{code}/offboarding", (string code, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.offboarding.view", ct: ct, run: async caller =>
            await s.GetAsync(caller, code, ct).ConfigureAwait(false) is { } view ? Results.Ok(view) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapPost("/customers/{code}/offboarding/close-request", (string code, PlatformCloseBody body, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.request.ask", ct: ct, run: async caller =>
            OffboardingResult(await s.AskCloseAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/offboarding/copy-statement", (string code, PlatformCopyBody body, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.offboarding.copy", ct: ct, run: async caller =>
            OffboardingResult(await s.RecordCopyAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/offboarding/delete-request", (string code, PlatformDeleteBody body, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.request.ask", ct: ct, run: async caller =>
            OffboardingResult(await s.AskDeleteAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/offboarding/delete", (string code, PlatformStartDeletionBody body, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Delete, "platform.offboarding.start", ct: ct, run: async caller =>
            OffboardingResult(await s.StartDeletionAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Delete);
        Signed(api.MapPost("/customers/{code}/offboarding/outside-confirmed", (string code, PlatformNoteBody body, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.offboarding.outside_confirmed", ct: ct, run: async caller =>
            OffboardingResult(await s.ConfirmOutsideAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Lifecycle);
        Signed(api.MapGet("/customers/{code}/offboarding/certificate", (string code, IPlatformOffboarding s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.offboarding.certificate", ct: ct, run: async caller =>
            await s.CertificateAsync(caller, code, Request(http), ct).ConfigureAwait(false) is { } certificate ? Results.Ok(certificate) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);

        Signed(api.MapPost("/customers/{code}/move-request", (string code, PlatformMoveBody body, IPlatformMoves s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.request.ask", ct: ct, run: async caller =>
            RequestResult(await s.AskAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status201Created))), "action", Lifecycle);
        Signed(api.MapPost("/customers/{code}/move", (string code, PlatformMoveBody body, IPlatformMoves s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.move.start", ct: ct, run: async caller =>
            OperationResult(await s.StartAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status202Accepted))), "action", Lifecycle);
        Signed(api.MapGet("/customers/{code}/move", (string code, IPlatformMoves s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.move.state", ct: ct, run: async caller =>
            await s.StateAsync(caller, code, ct).ConfigureAwait(false) is { } state ? Results.Ok(state) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapPost("/customers/{code}/move-abort", (string code, PlatformMoveBody body, IPlatformMoves s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Lifecycle, "platform.move.abort", ct: ct, run: async caller =>
            OperationResult(await s.AbortAsync(caller, code, body, Request(http), ct).ConfigureAwait(false), StatusCodes.Status200OK))), "action", Lifecycle);
    }

    private static IResult OffboardingResult(PlatformOffboardingResult result, int okStatus) =>
        result.Done ? Results.Json(result.View, statusCode: okStatus)
        : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound)
        : Problem(ErrorStatus(result.Errors[0]), result.Errors[0], result.Errors);
}
