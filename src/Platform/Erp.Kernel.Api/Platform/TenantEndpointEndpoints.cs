using System.Globalization;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Domain.ControlPlane;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.Platform;

/// <summary>The lookup's call limits (host settings <c>Platform:EndpointLookup:PerAddressPerMinute</c> and <c>:PerMinute</c>; R-850).</summary>
public sealed class TenantEndpointLookupOptions
{
    /// <summary>Calls one address (an IPv6 /64) may make in a minute. Default 10.</summary>
    public int PerAddressPerMinute { get; init; } = 10;

    /// <summary>Calls the whole host answers in a minute. Default 600.</summary>
    public int PerMinute { get; init; } = 600;
}

/// <summary>The answer of a found code: the host name and nothing else.</summary>
public sealed record TenantEndpointAnswer(string Host);

/// <summary>
/// <c>GET /api/public/tenant-endpoint?code=</c> (slice S1.65b Build item 6, R-622, R-850): the phone's setup turns a company code into the customer's host name.
/// It answers only on the vendor's control-plane host names (<c>Platform:HostNames</c>: a platform endpoint, so a customer's host answers it like a path that does
/// not exist), needs no login and reads no customer database. Unknown, inactive and malformed codes get one identical answer (404 with the same fixed body); the
/// work is one registry query for every well-formed code, whatever the customer's state. Call limits per address and for the whole host come first (429 with
/// <c>Retry-After</c>). Nothing is logged but the outcome counts of the framework; the code is never written to a log.
/// </summary>
public static class TenantEndpointEndpoints
{
    public const string Route = "/api/public/tenant-endpoint";

    /// <summary>The one answer of a code that gives nothing (fixed bytes, so an unknown and a suspended code cannot be told apart by the body).</summary>
    public static readonly string NotFoundBody = "{\"status\":404,\"title\":\"" + TenantEndpointRules.NotFound + "\"}";

    public static IEndpointRouteBuilder MapTenantEndpointLookup(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet(Route, async (string? code, HttpContext http, ITenantEndpointLookup lookup, TenantEndpointRateCounters counters, TenantEndpointLookupOptions limits, IClock clock, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                var decision = counters.TryAcquire(TenantEndpointRules.AddressKey(http.Connection.RemoteIpAddress), limits.PerAddressPerMinute, limits.PerMinute, clock.UtcNow);
                if (!decision.Allowed)
                {
                    http.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                    return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: TenantEndpointRules.RateLimited,
                        extensions: new Dictionary<string, object?> { ["limit"] = decision.Limit, ["retryAfterSeconds"] = decision.RetryAfterSeconds });
                }

                return await lookup.HostOfAsync(code, ct).ConfigureAwait(false) is { } host
                    ? Results.Ok(new TenantEndpointAnswer(host))
                    : Results.Text(NotFoundBody, "application/problem+json", System.Text.Encoding.UTF8, StatusCodes.Status404NotFound);
            })
            .AllowAnonymous()
            .WithTags("platform.public")
            .WithMetadata(new PlatformEndpointMetadata("public", null));
        return app;
    }
}
