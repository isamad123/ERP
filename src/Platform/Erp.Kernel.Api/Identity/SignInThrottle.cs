using System.Globalization;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.Kernel.Api.Identity;

/// <summary>The host's limit of failed sign-in answers (host setting <c>SignIn:FailuresPerAddressPerMinute</c>, default 60; 0 switches it off, for a front proxy that limits instead).</summary>
public sealed class SignInThrottleOptions
{
    public int FailuresPerAddressPerMinute { get; init; } = 60;
}

/// <summary>
/// The per-address limit of failed sign-ins (slice S1.76b, R-1801, closing R-574). It covers every anonymous sign-in step of a customer and of the vendor console by their
/// endpoint metadata, so a new step is covered without a change here; a step whose secret cannot be guessed and that fails in normal use (a refresh, a wipe confirmation) opts
/// out with <see cref="UncountedSignInMetadata"/>. An address (an IPv6 /64) that reached the limit on a step gets 429 with <c>Retry-After</c> before any work until the next
/// minute, whatever it sends, so the answer says nothing about an account. The address is never logged.
/// </summary>
public static partial class SignInThrottle
{
    /// <summary>Call after <c>UseRouting</c> and the trusted-proxy handling, before tenant resolution.</summary>
    public static IApplicationBuilder UseErpSignInThrottle(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var limit = app.ApplicationServices.GetRequiredService<SignInThrottleOptions>().FailuresPerAddressPerMinute;
        if (limit < 0)
        {
            throw new InvalidOperationException("SignIn:FailuresPerAddressPerMinute must be 0 (off) or a positive number.");
        }

        if (limit == 0)
        {
            return app;
        }

        var counters = app.ApplicationServices.GetRequiredService<FailedSignInCounters>();
        var clock = app.ApplicationServices.GetRequiredService<IClock>();
        var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Erp.SignInThrottle");
        return app.Use(async (context, next) =>
        {
            if (Step(context) is not { } step || TenantEndpointRules.AddressKey(context.Connection.RemoteIpAddress) is not { } address)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var key = address + " " + step;
            if (counters.Blocked(key, limit, clock.UtcNow) is { } wait)
            {
                context.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
                await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: TenantEndpointRules.RateLimited,
                    extensions: new Dictionary<string, object?> { ["limit"] = "address", ["retryAfterSeconds"] = wait }).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
            if (context.Response.StatusCode == StatusCodes.Status401Unauthorized && counters.Count(key, limit, clock.UtcNow))
            {
                LimitReached(log, step, limit);
            }
        });
    }

    /// <summary>The route of a counted sign-in step, or null for every other request.</summary>
    private static string? Step(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || context.GetEndpoint() is not RouteEndpoint endpoint)
        {
            return null;
        }

        var anonymous = endpoint.Metadata.GetMetadata<IdentityEndpointMetadata>() is { Kind: "anonymous" } || endpoint.Metadata.GetMetadata<PlatformEndpointMetadata>() is { Kind: "anonymous" };
        return anonymous && endpoint.Metadata.GetMetadata<UncountedSignInMetadata>() is null ? endpoint.RoutePattern.RawText : null;
    }

    [LoggerMessage(EventId = 6111, Level = LogLevel.Warning, Message = "One address reached {Limit} failed attempts in a minute on {Step}; it is answered 429 until the next minute. The attempts and their addresses are in the sign-in log.")]
    private static partial void LimitReached(ILogger logger, string step, int limit);
}
