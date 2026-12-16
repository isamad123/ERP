using System.Security.Claims;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Recruitment;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Recruitment;

/// <summary>
/// The public careers endpoints (slice S1.66 Build items 3 to 5; FR-HRM-REC-03; D-02): anonymous, on the customer's own host (the tenant comes from the host name
/// only), gated by the entitlement <c>hrm.recruitment</c> (unlicensed: the same 404 as an unknown path) and listed in the isolation suite's reviewed public list.
/// Every call runs as the system, never as a signed-in user, even if the caller sends a token. Answers that concern a candidate are never cached; the posting
/// list and a posting may be cached for a minute. Bodies are small: JSON calls take at most 16 KB, an application at most 64 MB in all with six files.
/// </summary>
public static class CareersEndpoints
{
    public const string Prefix = "/api/public/careers";
    private const string Resource = "hrm.job_postings";
    private const long JsonLimit = 16 * 1024;
    private const long ApplyLimit = 64L * 1024 * 1024;
    private const int MaxFiles = 6;
    private const int MaxData = 64 * 1024;
    private static readonly EntitlementMetadata Recruitment = new(RecruitmentNames.Entitlement, "hrm");

    public static IEndpointRouteBuilder MapHrmCareersEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Public(app.MapGet(Prefix, async (HttpContext http, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.SiteAsync(Caller(http), ct).ConfigureAwait(false))));
        Public(app.MapGet(Prefix + "/feed", async (HttpContext http, string? format, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.FeedAsync(Caller(http), format, http.Request.Scheme + "://" + http.Request.Host.Value, ct).ConfigureAwait(false))));
        Public(app.MapGet(Prefix + "/postings", async (HttpContext http, string? search, Guid? locationId, Guid? departmentId, string? employmentType, int? page, int? pageSize, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.PostingsAsync(Caller(http), new CareersQuery(search, locationId, departmentId, employmentType, page ?? 1, pageSize ?? 20), ct).ConfigureAwait(false))));
        Public(app.MapGet(Prefix + "/postings/{publicId}", async (HttpContext http, string publicId, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.PostingAsync(Caller(http), publicId, ct).ConfigureAwait(false))));
        Public(app.MapGet(Prefix + "/postings/{publicId}/form", async (HttpContext http, string publicId, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.FormAsync(Caller(http), publicId, ct).ConfigureAwait(false))));
        Public(app.MapPost(Prefix + "/codes", async (HttpContext http, ICareersService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<CodeRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.SendCodeAsync(Caller(http), body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapPost(Prefix + "/postings/{publicId}/applications", async (HttpContext http, string publicId, ICareersService s, CancellationToken ct) =>
        {
            // Review S1.66 M2: the switch, the call limits and the posting are checked before a byte of the body is read, and the body may be no larger than the
            // customer's upload limit allows (each file at most that limit), read once into one buffer per file.
            var caller = Caller(http);
            var (refusal, maxFile, maxBody) = await s.AdmitApplicationAsync(caller, publicId, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return Answer(http, refusal);
            }

            if (http.Request.ContentLength > maxBody)
            {
                return Answer(http, new CareersResult(413, Error: "errors.hrm.careers.file_too_large"));
            }

            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                size.MaxRequestBodySize = Math.Min(maxBody, ApplyLimit);
            }

            var read = await ReadApplicationAsync(http, maxFile, ct).ConfigureAwait(false);
            return read.Failure is { } failure ? Answer(http, failure) : Answer(http, await s.ApplyAsync(caller, publicId, read.Data, read.Files, ct).ConfigureAwait(false));
        }).DisableAntiforgery().WithMetadata(new RequestFormLimitsAttribute { MultipartBodyLengthLimit = ApplyLimit, ValueLengthLimit = MaxData, ValueCountLimit = 8 }), ApplyLimit);
        Public(app.MapPost(Prefix + "/session", async (HttpContext http, ICareersService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<SignInRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.SignInAsync(Caller(http), body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapDelete(Prefix + "/session", async (HttpContext http, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.SignOutAsync(Caller(http), Session(http), ct).ConfigureAwait(false))));
        Public(app.MapGet(Prefix + "/me", async (HttpContext http, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.MeAsync(Caller(http), Session(http), ct).ConfigureAwait(false))));
        Public(app.MapPost(Prefix + "/me/applications/{id:guid}/withdraw", async (HttpContext http, Guid id, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.WithdrawAsync(Caller(http), Session(http), id, ct).ConfigureAwait(false))), JsonLimit);
        Public(app.MapPost(Prefix + "/me/talent-pool", async (HttpContext http, ICareersService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<PoolConsentRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.ConsentAsync(Caller(http), Session(http), body, ct).ConfigureAwait(false));
        }), JsonLimit);

        // Slice S1.66c: the offer page (single-use link and e-mailed code) and the candidate's own privacy actions.
        Public(app.MapGet(Prefix + "/offers/{token}", async (HttpContext http, string token, IOfferPublicService s, CancellationToken ct) =>
            Answer(http, await s.ViewAsync(Caller(http), token, ct).ConfigureAwait(false))));
        Public(app.MapPost(Prefix + "/offers/{token}/code", async (HttpContext http, string token, IOfferPublicService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<OfferCodeRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.CodeAsync(Caller(http), token, body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapPost(Prefix + "/offers/{token}/read", async (HttpContext http, string token, IOfferPublicService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<OfferReadRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.ReadAsync(Caller(http), token, body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapPost(Prefix + "/offers/{token}/decision", async (HttpContext http, string token, IOfferPublicService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<OfferDecisionRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.DecideAsync(Caller(http), token, body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapPost(Prefix + "/me/reference-consent", async (HttpContext http, ICareersService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<ReferenceConsentRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.ReferenceConsentAsync(Caller(http), Session(http), body, ct).ConfigureAwait(false));
        }), JsonLimit);
        Public(app.MapGet(Prefix + "/me/data", async (HttpContext http, ICareersService s, CancellationToken ct) =>
            Answer(http, await s.ExportAsync(Caller(http), Session(http), ct).ConfigureAwait(false))));
        Public(app.MapPost(Prefix + "/me/erasure", async (HttpContext http, ICareersService s, CancellationToken ct) =>
        {
            var body = await JsonAsync<ErasureRequest>(http, ct).ConfigureAwait(false);
            return body is null ? Answer(http, CareersResult.Invalid("errors.data.invalid_request")) : Answer(http, await s.EraseAsync(Caller(http), Session(http), body, ct).ConfigureAwait(false));
        }), JsonLimit);
        return app;
    }

    private static void Public(RouteHandlerBuilder endpoint, long? sizeLimit = null)
    {
        endpoint.AllowAnonymous().WithTags("careers").WithMetadata(new HrmEndpointMetadata("public", Resource, "-"), Recruitment);
        if (sizeLimit is { } limit)
        {
            endpoint.WithMetadata(new RequestSizeLimitAttribute(limit));
        }
    }

    /// <summary>The caller as the service may know it, and the request made to act as the system (any token the caller sent is ignored).</summary>
    private static CareersCaller Caller(HttpContext http)
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity());
        http.Items[PublicRequestActor.ItemKey] = PublicRequestActor.SystemUserId;
        var language = http.Request.Query["lang"].ToString() == "ur" ? "ur" : "en";
        return new CareersCaller(http.Connection.RemoteIpAddress?.ToString(), language);
    }

    private static string? Session(HttpContext http)
    {
        var value = http.Request.Headers[RecruitmentNames.SessionHeader].ToString();
        return value.Length is > 0 and <= 200 ? value : null;
    }

    private static IResult Answer(HttpContext http, CareersResult result)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = result.Cacheable && result.Status == 200 ? "public, max-age=60" : "no-store";
        headers["X-Content-Type-Options"] = "nosniff";
        if (result.RetryAfter is { } retry)
        {
            headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (result.Status == 204)
        {
            return Results.NoContent();
        }

        if (result.Error is not null)
        {
            var extensions = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (result.Fields is { Count: > 0 } fields)
            {
                extensions["errors"] = fields;
            }

            return Results.Problem(statusCode: result.Status, title: result.Error, extensions: extensions);
        }

        if (result.Body is JobBoardFeed feed)
        {
            return Results.Text(feed.Body, feed.ContentType, statusCode: result.Status);
        }

        return Results.Json(result.Body, statusCode: result.Status);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static async Task<T?> JsonAsync<T>(HttpContext http, CancellationToken ct)
        where T : class
    {
        if (!http.Request.HasJsonContentType())
        {
            return null;
        }

        try
        {
            return await http.Request.ReadFromJsonAsync<T>(Web, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ApplicationRead(ApplyData? Data, IReadOnlyList<CareerFile> Files, CareersResult? Failure);

    /// <summary>Reads the application form: part <c>data</c> (JSON) and the files <c>resume</c> and <c>file_&lt;question id&gt;</c>.</summary>
    private static async Task<ApplicationRead> ReadApplicationAsync(HttpContext http, long maxFile, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
        {
            return new ApplicationRead(null, [], CareersResult.Invalid("errors.data.invalid_request"));
        }

        IFormCollection form;
        try
        {
            form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
        {
            return new ApplicationRead(null, [], new CareersResult(413, Error: "errors.hrm.careers.file_too_large"));
        }

        if (form.Files.Count > MaxFiles)
        {
            return new ApplicationRead(null, [], CareersResult.Invalid("errors.data.invalid_request"));
        }

        ApplyData? data;
        try
        {
            var raw = form["data"].ToString();
            data = raw.Length is > 0 and <= MaxData ? JsonSerializer.Deserialize<ApplyData>(raw, Web) : null;
        }
        catch (JsonException)
        {
            data = null;
        }

        var files = new List<CareerFile>();
        foreach (var file in form.Files)
        {
            if (file.Length > maxFile)
            {
                return new ApplicationRead(null, [], new CareersResult(413, Error: "errors.hrm.careers.file_too_large"));
            }

            var content = new byte[file.Length];
            await using var stream = file.OpenReadStream();
            await stream.ReadExactlyAsync(content, ct).ConfigureAwait(false);
            files.Add(new CareerFile(file.Name, file.FileName, content));
        }

        return new ApplicationRead(data, files, data is null ? CareersResult.Invalid("errors.data.invalid_request") : null);
    }
}
