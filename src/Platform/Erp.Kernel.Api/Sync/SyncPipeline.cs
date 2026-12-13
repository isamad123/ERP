using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Sync;

/// <summary>
/// The mobile API conventions in the request pipeline (slice S1.61b Build items 6 and 7; FR-HRM-API-03, API-04, API-07, API-08, FR-KRN-INT-11). Call after
/// <c>UseErpDeviceSessions</c> (the phone is checked first) and before authorization and the endpoints:
/// <list type="bullet">
/// <item>the rate limits per phone, person and customer (429 with <c>Retry-After</c>);</item>
/// <item>the receipt filter of mobile commands sent with <c>Idempotency-Key</c>;</item>
/// <item>conditional reads (<c>ETag</c> and <c>If-None-Match</c>, 304) for a phone's GET answers.</item>
/// </list>
/// Browser and API-key requests pass untouched, except that a key on an endpoint that is not a mobile command is refused (never silently ignored).
/// </summary>
public static class SyncPipeline
{
    /// <summary>The most bytes of a command's body hashed for the receipt (larger bodies are refused by the command's own limits first).</summary>
    private const int MaxCommandBody = 1024 * 1024;

    public static IApplicationBuilder UseErpMobileConventions(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            var device = context.RequestServices.GetService<CurrentDeviceSession>();
            var phone = device is { IsDeviceSession: true };
            if (phone)
            {
                var limiter = context.RequestServices.GetRequiredService<IMobileRateLimiter>();
                var decision = await limiter.TryAcquireAsync(device!.UserId!.Value, device.DeviceId!.Value, context.RequestAborted).ConfigureAwait(false);
                if (!decision.Allowed)
                {
                    context.Response.Headers.RetryAfter = decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                    await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: SyncErrors.RateLimited,
                        extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = decision.RetryAfterSeconds, ["limit"] = decision.Dimension }).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }
            }

            var key = context.User.Identity?.IsAuthenticated == true ? context.Request.Headers[SyncCodes.IdempotencyKeyHeader].ToString() : string.Empty; // unauthenticated: the endpoint's own 401
            var command = context.GetEndpoint()?.Metadata.GetMetadata<MobileCommandMetadata>();
            if (key.Length > 0 && command is null)
            {
                if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                {
                    await ConditionalAsync(context, next, phone).ConfigureAwait(false);
                    return;
                }

                await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: SyncErrors.KeyNotSupported).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            if (key.Length > 0 && command is not null)
            {
                await CommandAsync(context, next, command.Command, key).ConfigureAwait(false);
                return;
            }

            await ConditionalAsync(context, next, phone).ConfigureAwait(false);
        });
    }

    private static async Task CommandAsync(HttpContext context, RequestDelegate next, string command, string key)
    {
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        if (body is null)
        {
            await Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: SyncErrors.HeaderInvalid).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(context.Request.Method + "\n" + context.Request.Path + context.Request.QueryString + "\n").Concat(body).ToArray()));
        var headers = context.Request.Headers;
        await using var gate = context.RequestServices.GetRequiredService<IClientActionGate>();
        var admission = await gate.AdmitAsync(new ClientActionRequest(command, key, hash, Header(headers, SyncCodes.CapturedAtHeader), Header(headers, SyncCodes.DeviceTimeHeader),
            Header(headers, "If-Match")), context.RequestAborted).ConfigureAwait(false);
        switch (admission.Kind)
        {
            case ClientActionAdmissionKind.Refuse:
                await Results.Problem(statusCode: admission.Status, title: admission.ErrorKey).ExecuteAsync(context).ConfigureAwait(false);
                return;
            case ClientActionAdmissionKind.Answer:
                await AnswerAsync(context, admission.Status, admission.Receipt!).ConfigureAwait(false);
                return;
        }

        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        var status = context.Response.StatusCode;
        var title = status >= 400 ? ProblemTitle(buffer.ToArray()) : null;
        if (!await gate.CompleteAsync(status, title, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.Clear();
            await Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: SyncErrors.NotRecorded).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var current = context.RequestServices.GetRequiredService<CurrentClientAction>();
        if (current.IsPresent)
        {
            context.Response.Headers[SyncCodes.ReceivedAtHeader] = current.ReceivedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>The stored answer of a key (a retry, or a refusal the filter recorded): the first status and the receipt; a refusal as problem details carrying it.</summary>
    private static async Task AnswerAsync(HttpContext context, int status, ClientActionReceipt receipt)
    {
        context.Response.Headers[SyncCodes.ReceivedAtHeader] = receipt.ReceivedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        if (receipt.Replayed)
        {
            context.Response.Headers[SyncCodes.ReplayedHeader] = "true";
        }

        if (status >= 400)
        {
            await Results.Problem(statusCode: status, title: receipt.ErrorCode, extensions: new Dictionary<string, object?> { ["receipt"] = receipt }).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await Results.Json(receipt, ClientActionAnswers.Json, statusCode: status).ExecuteAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// A phone's GET answer carries a weak <c>ETag</c> of its body; a request whose <c>If-None-Match</c> names it is answered 304 without a body (FR-HRM-API-08).
    /// Other requests pass untouched.
    /// </summary>
    private static async Task ConditionalAsync(HttpContext context, RequestDelegate next, bool phone)
    {
        if (!phone || !HttpMethods.IsGet(context.Request.Method))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        if (context.Response.StatusCode == StatusCodes.Status200OK && !context.Response.Headers.ContainsKey("ETag"))
        {
            var tag = "W/\"" + Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()))[..32] + "\"";
            context.Response.Headers.ETag = tag;
            var asked = context.Request.Headers.IfNoneMatch.ToString();
            if (asked.Length > 0 && asked.Split(',').Select(t => t.Trim()).Any(t => t == tag || t == "*"))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                context.Response.ContentLength = 0;
                context.Response.Headers.ContentType = default;
                return;
            }
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request)
    {
        request.EnableBuffering(MaxCommandBody);
        using var copy = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted).ConfigureAwait(false)) > 0)
        {
            if (copy.Length + read > MaxCommandBody)
            {
                return null;
            }

            await copy.WriteAsync(chunk.AsMemory(0, read), request.HttpContext.RequestAborted).ConfigureAwait(false);
        }

        request.Body.Position = 0;
        return copy.ToArray();
    }

    private static string? Header(IHeaderDictionary headers, string name) => headers.TryGetValue(name, out var v) && v.Count > 0 ? v.ToString() : null;

    private static string? ProblemTitle(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
