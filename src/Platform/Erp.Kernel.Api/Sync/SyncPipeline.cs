using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Domain.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Sync;

/// <summary>Marks a phone's write that is not a command (no <c>Idempotency-Key</c>) and needs more than one database connection: it takes one of the customer's lanes for writes that may take long (S1.76c, R-1812).</summary>
public sealed record PhoneWriteLaneMetadata;

/// <summary>
/// The mobile API conventions in the request pipeline (slice S1.61b Build items 6 and 7; FR-HRM-API-03, API-04, API-07, API-08, FR-KRN-INT-11). Call after
/// <c>UseErpDeviceSessions</c> (the phone is checked first) and before authorization and the endpoints:
/// <list type="bullet">
/// <item>the rate limits per phone, person and customer (429 with <c>Retry-After</c>);</item>
/// <item>the receipt filter of mobile commands sent with <c>Idempotency-Key</c>;</item>
/// <item>the lanes of phone writes: commands and the endpoints marked <see cref="PhoneWriteLaneMetadata"/> run a few at a time per customer (S1.76c, R-1812);</item>
/// <item>conditional reads (<c>ETag</c> and <c>If-None-Match</c>, 304) for a phone's GET answers.</item>
/// </list>
/// Browser and API-key requests pass untouched, except that a key on an endpoint that is not a mobile command is refused (never silently ignored).
/// </summary>
public static class SyncPipeline
{
    /// <summary>The most bytes of a command's body hashed for the receipt (larger bodies are refused by the command's own limits first).</summary>
    private const int MaxCommandBody = 1024 * 1024;

    /// <summary>The largest phone GET answer kept in memory for its <c>ETag</c>; a larger one streams without a tag.</summary>
    private const int MaxTaggedBody = 4 * 1024 * 1024;

    /// <summary>What a phone is told to wait when no lane came free (seconds).</summary>
    private const int BusyRetrySeconds = 5;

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
                await CommandAsync(context, next, command.Command, key, phone).ConfigureAwait(false);
                return;
            }

            if (phone && context.GetEndpoint()?.Metadata.GetMetadata<PhoneWriteLaneMetadata>() is not null)
            {
                await InLaneAsync(context, PhoneWriteKind.Lengthy, _ => next(context)).ConfigureAwait(false);
                return;
            }

            await ConditionalAsync(context, next, phone).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Runs a phone's write in one of the customer's lanes (<see cref="IPhoneWriteLanes"/>), or answers 429 when none came free: the app keeps the action and tries again. The request's body is read
    /// before (a slow connection never holds a lane).
    /// </summary>
    private static async Task InLaneAsync(HttpContext context, PhoneWriteKind kind, Func<IDisposable, Task> write)
    {
        var tenant = context.RequestServices.GetRequiredService<ITenantContext>().TenantCode;
        using var lane = await context.RequestServices.GetRequiredService<IPhoneWriteLanes>().EnterAsync(tenant, kind, context.RequestAborted).ConfigureAwait(false);
        if (lane is null)
        {
            context.Response.Headers.RetryAfter = BusyRetrySeconds.ToString(CultureInfo.InvariantCulture);
            await Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: SyncErrors.RateLimited,
                extensions: new Dictionary<string, object?> { ["retryAfterSeconds"] = BusyRetrySeconds, ["limit"] = "busy" }).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await write(lane).ConfigureAwait(false);
    }

    private static async Task CommandAsync(HttpContext context, RequestDelegate next, string command, string key, bool phone)
    {
        // Review S1.76c M1: the arrival is read here, before the body and the lane; the phone's clock is judged against it.
        var arrived = context.RequestServices.GetRequiredService<IClock>().UtcNow;
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        if (body is null)
        {
            await Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: SyncErrors.HeaderInvalid).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        if (!phone)
        {
            await ReceivedAsync(context, next, command, key, body, arrived, null).ConfigureAwait(false); // a key is for phones only: the filter refuses it without a lane
            return;
        }

        await InLaneAsync(context, PhoneWriteKind.Command, lane => ReceivedAsync(context, next, command, key, body, arrived, lane)).ConfigureAwait(false);
    }

    /// <summary>The receipt filter around a command whose body was read, inside a lane; the lane is given back before the answer goes out over the phone's network.</summary>
    private static async Task ReceivedAsync(HttpContext context, RequestDelegate next, string command, string key, byte[] body, DateTimeOffset arrived, IDisposable? lane)
    {
        // Review S1.64b L1 (R-970): the receipt keeps a hash keyed with the customer's data key, so a body (a phone punch's position, for example) cannot be found again by
        // trying values against a receipt row in a backup or a copy. The unkeyed hash is only compared with receipts written before this rule.
        var material = Encoding.UTF8.GetBytes(context.Request.Method + "\n" + context.Request.Path + context.Request.QueryString + "\n").Concat(body).ToArray();
        var encryptor = await context.RequestServices.GetRequiredService<IFieldEncryptorProvider>().GetAsync(context.RequestAborted).ConfigureAwait(false);
        var hash = RequestHashes.Keyed(encryptor, material);
        var legacy = Convert.ToHexStringLower(SHA256.HashData(material));
        var headers = context.Request.Headers;
        var gate = context.RequestServices.GetRequiredService<IClientActionGate>();
        var admission = await gate.AdmitAsync(new ClientActionRequest(command, key, hash, Header(headers, SyncCodes.CapturedAtHeader), Header(headers, SyncCodes.DeviceTimeHeader),
            Header(headers, "If-Match"), legacy, arrived), context.RequestAborted).ConfigureAwait(false);
        if (admission.Kind != ClientActionAdmissionKind.Proceed)
        {
            await SendAsync(context, admission).ConfigureAwait(false);
            return;
        }

        var current = context.RequestServices.GetRequiredService<CurrentClientAction>();
        var original = context.Response.Body;
        var before = context.Response.Headers.ToArray(); // what stands in front of every answer (Api-Version, Api-Supported-Versions, security headers)
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (ClientActionSupersededException) when (current.Superseded)
        {
            // Another copy of this key recorded first; this copy's transaction was rolled back. The first copy's receipt is answered below.
        }
        finally
        {
            context.Response.Body = original;
        }

        var status = context.Response.StatusCode;
        var title = status >= 400 ? ProblemTitle(buffer.ToArray()) : null;
        var completion = await gate.CompleteAsync(status, title, context.RequestAborted).ConfigureAwait(false);
        if (completion.Kind != ClientActionAdmissionKind.Proceed)
        {
            // The command's own answer goes, headers and all; the headers of every answer stay (S1.76a, R-1796: a recorded refusal named no API version).
            context.Response.Clear();
            foreach (var (name, value) in before)
            {
                context.Response.Headers[name] = value;
            }

            await SendAsync(context, completion).ConfigureAwait(false);
            return;
        }

        if (current.IsPresent)
        {
            context.Response.Headers[SyncCodes.ReceivedAtHeader] = current.ReceivedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }

        lane?.Dispose();
        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted).ConfigureAwait(false);
    }

    private static Task SendAsync(HttpContext context, ClientActionAdmission answer) =>
        answer.Kind == ClientActionAdmissionKind.Answer
            ? AnswerAsync(context, answer.Status, answer.Receipt!)
            : Results.Problem(statusCode: answer.Status, title: answer.ErrorKey).ExecuteAsync(context);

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
    /// Only JSON answers are hashed (review S1.61b L4): a file, a download or any other content passes straight through, unbuffered, with range requests intact.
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
        await using var tee = new JsonOnlyBuffer(context.Response, original);
        context.Response.Body = tee;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = original;
        }

        if (!tee.Buffering)
        {
            return; // streamed through already (a file or a non-JSON answer)
        }

        var body = tee.Buffered;
        if (context.Response.StatusCode == StatusCodes.Status200OK && !context.Response.Headers.ContainsKey("ETag"))
        {
            var tag = "W/\"" + Convert.ToHexStringLower(SHA256.HashData(body.Span))[..32] + "\"";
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

        await original.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Decides at the first write: a JSON answer without <c>Content-Disposition</c> (and at most <see cref="MaxTaggedBody"/> bytes) is kept in memory for its
    /// <c>ETag</c>; anything else is written straight to the response.
    /// </summary>
    private sealed class JsonOnlyBuffer(HttpResponse response, Stream inner) : Stream
    {
        private MemoryStream? _buffer;
        private bool _decided;

        public bool Buffering => _buffer is not null || !_decided;

        public ReadOnlyMemory<byte> Buffered => _buffer is null ? ReadOnlyMemory<byte>.Empty : _buffer.GetBuffer().AsMemory(0, (int)_buffer.Length);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => _decided && _buffer is null ? inner.FlushAsync(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_decided)
            {
                _decided = true;
                var type = response.ContentType ?? string.Empty;
                var json = type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) || type.StartsWith("application/problem+json", StringComparison.OrdinalIgnoreCase);
                if (json && !response.Headers.ContainsKey("Content-Disposition") && (response.ContentLength is not { } n || n <= MaxTaggedBody))
                {
                    _buffer = new MemoryStream();
                }
            }

            if (_buffer is null)
            {
                await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (_buffer.Length + buffer.Length > MaxTaggedBody)
            {
                // Too large to tag: send what was kept and stream the rest.
                var kept = _buffer;
                _buffer = null;
                await inner.WriteAsync(kept.GetBuffer().AsMemory(0, (int)kept.Length), cancellationToken).ConfigureAwait(false);
                await kept.DisposeAsync().ConfigureAwait(false);
                await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                return;
            }

            await _buffer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override async ValueTask DisposeAsync()
        {
            if (_buffer is not null)
            {
                await _buffer.DisposeAsync().ConfigureAwait(false);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }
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
