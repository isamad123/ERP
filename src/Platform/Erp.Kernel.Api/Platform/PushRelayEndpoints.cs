using System.Globalization;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Kernel.Api.Audit;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

/// <summary>
/// The vendor's push relay (slice S1.77a Build item 1; FR-KRN-NTF-09; R-770): <c>POST /api/push-relay/send</c> and <c>POST /api/push-relay/installations</c>.
/// They are platform endpoints of the kind <c>relay</c>: they answer only on the platform host names (a customer's host answers them like a path that does not
/// exist, D-02), need no login and no token, and are authenticated by the installation key's signature of the request (<see cref="PushRelayProtocol"/>).
/// The body is read only up to <see cref="PushRelayProtocol.MaxBodyBytes"/>; nothing of a request is logged. Reviewed list:
/// <c>EndpointInventory.PlatformRelay</c> (tests).
/// </summary>
public static class PushRelayEndpoints
{
    public const string Kind = "relay";

    public static IEndpointRouteBuilder MapPushRelayEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(PushRelayProtocol.SendPath, async (HttpContext http, IPushRelaySender relay, CancellationToken ct) =>
                await RunAsync(http, PushRelayProtocol.SendPath, relay.SendAsync, ct).ConfigureAwait(false))
            .AllowAnonymous()
            .WithTags("platform.push_relay")
            .WithMetadata(new PlatformEndpointMetadata(Kind, null));
        app.MapPost(PushRelayProtocol.RegisterPath, async (HttpContext http, IPushRelayRegistration relay, CancellationToken ct) =>
                await RunAsync(http, PushRelayProtocol.RegisterPath, relay.RegisterAsync, ct).ConfigureAwait(false))
            .AllowAnonymous()
            .WithTags("platform.push_relay")
            .WithMetadata(new PlatformEndpointMetadata(Kind, null));
        // S1.74a2 (FR-KRN-ENT-11, R-1378): the licence service, signed by the same installation key (LicenceServiceVendor).
        app.MapPost(LicenceServiceProtocol.ActivationPath, async (HttpContext http, ILicenceServiceVendor service, CancellationToken ct) =>
                await RunAsync(http, LicenceServiceProtocol.ActivationPath, service.ActivateAsync, ct).ConfigureAwait(false))
            .AllowAnonymous()
            .WithTags("platform.licence_service")
            .WithMetadata(new PlatformEndpointMetadata(Kind, null));
        app.MapPost(LicenceServiceProtocol.UsagePath, async (HttpContext http, ILicenceServiceVendor service, CancellationToken ct) =>
                await RunAsync(http, LicenceServiceProtocol.UsagePath, service.ReportUsageAsync, ct).ConfigureAwait(false))
            .AllowAnonymous()
            .WithTags("platform.licence_service")
            .WithMetadata(new PlatformEndpointMetadata(Kind, null));
        return app;
    }

    private static async Task<IResult> RunAsync(HttpContext http, string path, Func<PushRelayRequest, CancellationToken, Task<PushRelayAnswer>> run, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var body = await ReadBodyAsync(http.Request, ct).ConfigureAwait(false);
        if (body is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: PushRelayErrors.ContentRefused);
        }

        var info = AuditCorrelation.Of(http);
        var answer = await run(new PushRelayRequest("POST", path, One(http, PushRelayProtocol.KeyHeader), One(http, PushRelayProtocol.TimeHeader), One(http, PushRelayProtocol.NonceHeader),
            One(http, PushRelayProtocol.SignatureHeader), body, info?.IpAddress ?? http.Connection.RemoteIpAddress?.ToString(), info?.CorrelationId), ct).ConfigureAwait(false);
        if (answer.RetryAfterSeconds is { } retry)
        {
            http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
        }

        if (answer.Error is null)
        {
            return Results.Json(answer.Body, statusCode: answer.Status);
        }

        var extensions = new Dictionary<string, object?>();
        if (answer.Problems is { Count: > 0 } problems)
        {
            extensions["problems"] = problems;
        }

        if (answer.Body is not null)
        {
            extensions["result"] = answer.Body;
        }

        return Results.Problem(statusCode: answer.Status, title: answer.Error, extensions: extensions.Count == 0 ? null : extensions);
    }

    /// <summary>A header sent exactly once, else null (two values are as good as none).</summary>
    private static string? One(HttpContext http, string name) =>
        http.Request.Headers.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

    /// <summary>The body, or null when it is larger than the relay reads.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > PushRelayProtocol.MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > PushRelayProtocol.MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
