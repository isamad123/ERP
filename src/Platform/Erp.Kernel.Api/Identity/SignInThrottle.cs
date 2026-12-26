using System.Globalization;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Erp.Kernel.Api.Identity;

/// <summary>
/// The host's limits of the anonymous sign-in steps per caller address and minute; 0 switches one off, for a front proxy that limits instead.
/// </summary>
public sealed class SignInThrottleOptions
{
    /// <summary>Failed answers of one step (host setting <c>SignIn:FailuresPerAddressPerMinute</c>).</summary>
    public int FailuresPerAddressPerMinute { get; init; } = 60;

    /// <summary>Requests for a password link (host setting <c>SignIn:PasswordLinksPerAddressPerMinute</c>): they always answer the same, so every one counts (review S1.76b L1).</summary>
    public int PasswordLinksPerAddressPerMinute { get; init; } = 20;

    /// <summary>How long an attempt waits for a place while the others of its address are still being answered, before it is refused.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The per-address limit of failed sign-ins (slice S1.76b, R-1801, closing R-574). It covers every anonymous sign-in step of a customer and of the vendor console by their
/// endpoint metadata, so a new step is covered without a change here; a step whose secret cannot be guessed and that fails in normal use (a refresh, a wipe confirmation) opts
/// out with <see cref="UncountedSignInMetadata"/>, and one that never says it failed counts every call (<see cref="EveryCallCountsMetadata"/>). An address (an IPv6 /64) that reached
/// the limit on a step gets 429 with <c>Retry-After</c> before any work until the next minute, whatever it sends, so the answer says nothing about an account. An attempt takes its
/// place before it is checked, so the limit also holds for requests sent at the same time (<see cref="FailedSignInCounters"/>). The address is in the customer's security event
/// (<see cref="ISignInLimitLog"/>), never in a log line.
/// </summary>
public static partial class SignInThrottle
{
    /// <summary>Call after <c>UseRouting</c> and the trusted-proxy handling, before tenant resolution.</summary>
    public static IApplicationBuilder UseErpSignInThrottle(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.ApplicationServices.GetRequiredService<SignInThrottleOptions>();
        if (options.FailuresPerAddressPerMinute < 0 || options.PasswordLinksPerAddressPerMinute < 0)
        {
            throw new InvalidOperationException("SignIn:FailuresPerAddressPerMinute and SignIn:PasswordLinksPerAddressPerMinute must be 0 (off) or a positive number.");
        }

        var counters = app.ApplicationServices.GetRequiredService<FailedSignInCounters>();
        var clock = app.ApplicationServices.GetRequiredService<IClock>();
        var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Erp.SignInThrottle");
        return app.Use(async (context, next) =>
        {
            if (Step(context, options) is not { Limit: > 0 } step || TenantEndpointRules.AddressKey(context.Connection.RemoteIpAddress) is not { } address)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            // Who shares a count is decided here and nowhere else.
            var key = address + " " + step.Route;
            if (await counters.EnterAsync(key, step.Limit, options.Patience, () => clock.UtcNow, context.RequestAborted).ConfigureAwait(false) is { } wait)
            {
                context.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
                await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: TenantEndpointRules.RateLimited,
                    extensions: new Dictionary<string, object?> { ["limit"] = "address", ["retryAfterSeconds"] = wait }).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            var reached = false;
            try
            {
                await next(context).ConfigureAwait(false);
            }
            finally
            {
                // A caller that hangs up before the answer counts as a failure: else every guess could be made without using the limit up.
                var unanswered = context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted;
                reached = counters.Leave(key, step.Limit, step.EveryCall || unanswered || context.Response.StatusCode == StatusCodes.Status401Unauthorized, clock.UtcNow);
            }

            if (reached)
            {
                LimitReached(log, step.Route, step.Limit);
                if (step.OfCustomer)
                {
                    await context.RequestServices.GetRequiredService<ISignInLimitLog>().RecordAsync(step.Route, step.Limit, context.Connection.RemoteIpAddress?.ToString(), CancellationToken.None).ConfigureAwait(false);
                }
            }
        });
    }

    private sealed record CountedStep(string Route, int Limit, bool EveryCall, bool OfCustomer);

    /// <summary>The counted sign-in step of the request, or null for every other request.</summary>
    private static CountedStep? Step(HttpContext context, SignInThrottleOptions options)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || context.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } route } endpoint)
        {
            return null;
        }

        var ofCustomer = endpoint.Metadata.GetMetadata<IdentityEndpointMetadata>() is { Kind: "anonymous" };
        if ((!ofCustomer && endpoint.Metadata.GetMetadata<PlatformEndpointMetadata>() is not { Kind: "anonymous" }) || endpoint.Metadata.GetMetadata<UncountedSignInMetadata>() is not null)
        {
            return null;
        }

        var everyCall = endpoint.Metadata.GetMetadata<EveryCallCountsMetadata>() is not null;
        return new CountedStep(route, everyCall ? options.PasswordLinksPerAddressPerMinute : options.FailuresPerAddressPerMinute, everyCall, ofCustomer);
    }

    [LoggerMessage(EventId = 6111, Level = LogLevel.Warning, Message = "One address reached {Limit} counted attempts in a minute on {Step}; it is answered 429 until the next minute. The address is in the customer's security events (iam.sign_in.limit_reached).")]
    private static partial void LimitReached(ILogger logger, string step, int limit);
}
