using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

public static partial class PlatformEndpoints
{
    /// <summary>
    /// UAT and sandbox copies (FR-KRN-TEN-05; slice S1.63b Build item 6, R-756): reads need <c>platform.environments.read</c>; making and retiring a copy need
    /// <c>platform.environments.manage</c>. Making one answers 202 and runs in the host's background; its progress is read back. Console hosts only.
    /// </summary>
    private static void MapEnvironmentEndpoints(RouteGroupBuilder api)
    {
        const string Read = PlatformPermissions.EnvironmentsRead;
        const string Manage = PlatformPermissions.EnvironmentsManage;
        Signed(api.MapGet("/environments", (string? code, IPlatformEnvironments s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.environments.list", ct: ct, run: async caller =>
            Results.Ok(new { items = await s.ListAsync(caller, code, ct).ConfigureAwait(false) }))), "action", Read);
        Signed(api.MapGet("/environments/{code}/report", (string code, IPlatformEnvironments s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.environments.report", ct: ct, run: async caller =>
            await s.ReportAsync(caller, code, ct).ConfigureAwait(false) is { } report ? Results.Ok(report) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapGet("/customers/{code}/environments/{kind}/progress", (string code, string kind, IPlatformEnvironments s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Read, "platform.environments.progress", ct: ct, run: async caller =>
            await s.ProgressAsync(caller, code, kind, ct).ConfigureAwait(false) is { } state ? Results.Ok(state) : Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound))), "action", Read);
        Signed(api.MapPost("/customers/{code}/environments", (string code, PlatformEnvironmentBody body, IPlatformEnvironments s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.environments.create", ct: ct, run: async caller =>
        {
            var result = await s.StartCreateAsync(caller, code, body, Request(http), ct).ConfigureAwait(false);
            return result.Done ? Results.Json(result.State, statusCode: StatusCodes.Status202Accepted) : Problem(StatusCodes.Status400BadRequest, result.Error ?? PlatformErrors.InvalidRequest);
        })), "action", Manage);
        Signed(api.MapPost("/environments/{code}/retire", (string code, PlatformRetireBody body, IPlatformEnvironments s, HttpContext http, CancellationToken ct) => AsCallerAsync(http, Manage, "platform.environments.retire", ct: ct, run: async caller =>
        {
            var result = await s.RetireAsync(caller, code, body.Reason, Request(http), ct).ConfigureAwait(false);
            return result.Done ? Results.NoContent() : result.NotFound ? Problem(StatusCodes.Status404NotFound, PlatformErrors.NotFound) : Problem(StatusCodes.Status400BadRequest, result.Error ?? PlatformErrors.InvalidRequest);
        })), "action", Manage);
    }
}
