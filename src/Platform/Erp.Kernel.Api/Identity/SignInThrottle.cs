using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Domain.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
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
/// <para><b>Who is not stopped with the address</b> (R-2321, product owner 2026-12-26): the people of every other customer, because each customer has its own count; and a phone or browser that
/// proves it was used before by the person who signs in (<see cref="IKnownDevices"/>), against a count of its own with the same limit. Only new devices wait. The refusal is the same for all, so
/// it tells nobody whether an account exists.</para>
/// </summary>
public static partial class SignInThrottle
{
    /// <summary>The body of a sign-in step is far smaller; a larger one is refused before anything is done with it.</summary>
    private const int MaxBody = 16 * 1024;

    /// <summary>Call after <c>UseRouting</c>, the trusted-proxy handling and tenant resolution: each customer has its own count.</summary>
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

            // The whole body first: a request that trickles in holds no place while it does (review S1.76b L7), and nothing below can meet a body it cannot read (M5).
            if (await ReadBodyAsync(context).ConfigureAwait(false) is { } unusable)
            {
                context.Response.StatusCode = unusable;
                return;
            }

            // Who shares a count is decided here and nowhere else: the caller's address at one customer (or the vendor console), or the known device of one person.
            var tenant = context.RequestServices.GetRequiredService<ITenantContext>();
            var place = tenant.IsResolved ? tenant.TenantCode : "console";
            var key = $"{place} {address} {step.Route}";
            var refused = await counters.EnterAsync(key, step.Limit, options.Patience, () => clock.UtcNow, context.RequestAborted).ConfigureAwait(false);
            if (refused is not null && tenant.IsResolved && await KnownOwnerAsync(context).ConfigureAwait(false) is { } owner)
            {
                key = $"{place} known {owner} {step.Route}";
                refused = await counters.EnterAsync(key, step.Limit, options.Patience, () => clock.UtcNow, context.RequestAborted).ConfigureAwait(false);
            }

            if (refused is { } wait)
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

    /// <summary>What a sign-in step's body says that matters here; read with the same serializer as the endpoint's own body, so both see the same name.</summary>
    private sealed record Proof(string? Login, ProofDevice? Device);

    private sealed record ProofDevice(string? InstallId);

    /// <summary>Reads the body into memory and rewinds it; the status to answer when it cannot be used: larger than a sign-in step's can be, broken, or its sender gone.</summary>
    private static async Task<int?> ReadBodyAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > MaxBody)
        {
            return StatusCodes.Status413PayloadTooLarge;
        }

        request.EnableBuffering();
        var buffer = new byte[4096];
        var total = 0;
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(buffer, context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                if ((total += read) > MaxBody)
                {
                    return StatusCodes.Status413PayloadTooLarge;
                }
            }
        }
        catch (BadHttpRequestException e)
        {
            return e.StatusCode;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            return StatusCodes.Status400BadRequest; // nobody reads it any more
        }

        request.Body.Position = 0;
        return null;
    }

    /// <summary>
    /// The person whose known device sends this step, or null. Asked only while the address is stopped. A step whose body names an account needs that name: a body that cannot be read, or
    /// that has none, proves nothing (review S1.76b M5). The later steps (a second factor, a link) name nobody and carry a secret of their own instead.
    /// </summary>
    private static async Task<Guid?> KnownOwnerAsync(HttpContext context)
    {
        // The endpoint's own body type says whether it has a name, so a new step is judged right without a change here.
        if (context.GetEndpoint()?.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType is not { } body || !context.Request.HasJsonContentType())
        {
            return null;
        }

        Proof? proof;
        try
        {
            proof = await context.Request.ReadFromJsonAsync<Proof>(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return null; // not a sign-in the endpoint would read either
        }
        finally
        {
            context.Request.Body.Position = 0;
        }

        if (proof is null || (string.IsNullOrWhiteSpace(proof.Login) && body.GetProperty(nameof(Proof.Login)) is not null))
        {
            return null;
        }

        return await context.RequestServices.GetRequiredService<IKnownDevices>()
            .OwnerAsync(BrowserCookies.KnownMark(context), proof.Device?.InstallId, proof.Login, context.RequestAborted).ConfigureAwait(false);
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
