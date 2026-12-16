using System.Security.Claims;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts;
using Erp.Hrm.Contracts.Relations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Erp.Hrm.Api.Relations;

/// <summary>
/// The public anonymous-report endpoints (slice S1.72b Build item 10, finding 5; FR-HRM-ERL-03, BR-14; threat model <c>docs/security/employee-relations-threat-model.md</c>):
/// anonymous, on the customer's own host (the tenant comes from the host name only), gated by the entitlement <c>hrm.relations</c> (unlicensed: the same 404 as an unknown
/// path), listed in the isolation suite's reviewed <c>RelationsPublic</c> list and probed by <c>RelationsPublicProbe</c>. Every call runs as the system, never as a
/// signed-in user, even if the caller sends a token; the request's audit context carries no client address (<see cref="WithheldClientAddressMetadata"/>); answers are
/// never cached; bodies are JSON of at most 16 KB. The code travels in the body, never in the address, so no proxy or server log keeps it.
/// </summary>
public static class RelationsPublicEndpoints
{
    public const string Prefix = "/api/public/relations";
    private const long JsonLimit = 16 * 1024;
    private static readonly EntitlementMetadata Licence = new(CaseNames.Entitlement, "hrm");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapHrmRelationsPublicEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        Public(app.MapGet(Prefix, async (HttpContext http, IAnonymousReports s, CancellationToken ct) =>
            Answer(http, await s.SiteAsync(Caller(http), ct).ConfigureAwait(false))));
        Public(app.MapPost(Prefix + "/reports", async (HttpContext http, IAnonymousReports s, CancellationToken ct) =>
            await JsonAsync<AnonymousReportSubmit>(http, ct).ConfigureAwait(false) is { } body
                ? Answer(http, await s.SubmitAsync(Caller(http), body, ct).ConfigureAwait(false))
                : Answer(http, CareersResult.Invalid("errors.data.invalid_request"))));
        Public(app.MapPost(Prefix + "/reports/status", async (HttpContext http, IAnonymousReports s, CancellationToken ct) =>
            await JsonAsync<AnonymousReportCode>(http, ct).ConfigureAwait(false) is { } body
                ? Answer(http, await s.StatusAsync(Caller(http), body, ct).ConfigureAwait(false))
                : Answer(http, CareersResult.Invalid("errors.data.invalid_request"))));
        Public(app.MapPost(Prefix + "/reports/messages", async (HttpContext http, IAnonymousReports s, CancellationToken ct) =>
            await JsonAsync<AnonymousReportMessage>(http, ct).ConfigureAwait(false) is { } body
                ? Answer(http, await s.MessageAsync(Caller(http), body, ct).ConfigureAwait(false))
                : Answer(http, CareersResult.Invalid("errors.data.invalid_request"))));
        return app;
    }

    private static void Public(RouteHandlerBuilder endpoint) =>
        endpoint.AllowAnonymous().WithTags("relations-public")
            .WithMetadata(new HrmEndpointMetadata("relations_public", CaseNames.Resource, "-"), Licence, new WithheldClientAddressMetadata(), new RequestSizeLimitAttribute(JsonLimit));

    /// <summary>The caller as the service may know it (language, and the address for the in-memory limit only), and the request made to act as the system.</summary>
    private static AnonymousCaller Caller(HttpContext http)
    {
        http.User = new ClaimsPrincipal(new ClaimsIdentity());
        http.Items[PublicRequestActor.ItemKey] = PublicRequestActor.SystemUserId;
        var language = http.Request.Query["lang"].ToString() == "ur" ? "ur" : "en";
        return new AnonymousCaller(http.Connection.RemoteIpAddress?.ToString(), language);
    }

    private static IResult Answer(HttpContext http, CareersResult result)
    {
        var headers = http.Response.Headers;
        headers.CacheControl = "no-store";
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Robots-Tag"] = "noindex, nofollow"; // finding 5: the page is not for search engines
        headers["Referrer-Policy"] = "no-referrer";
        if (result.RetryAfter is { } retry)
        {
            headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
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

        return Results.Json(result.Body, statusCode: result.Status);
    }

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
        catch (BadHttpRequestException)
        {
            return null;
        }
    }
}
