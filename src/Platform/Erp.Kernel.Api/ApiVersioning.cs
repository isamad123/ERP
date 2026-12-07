using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Erp.Kernel.Api;

/// <summary>
/// The API version rule (slice S1.53b, NFR-15, FR-KRN-INT-11, FR-HRM-API-01; policy in <c>docs/runbooks/api-versioning.md</c>). The
/// version is a whole major number. A client may name the version it was written for in the request header <c>Api-Version</c>; without
/// it the current version answers. A version the host does not serve is refused with 400 <c>errors.api.version_unsupported</c> and the
/// list it does serve, before any endpoint runs. Every <c>/api</c> answer carries <c>Api-Version</c> (the version that answered) and
/// <c>Api-Supported-Versions</c>. Release 1.0 serves version 1 only; from the next major version on, the previous major stays served for
/// at least one release (NFR-15), and an endpoint that differs between versions reads <see cref="RequestedVersion"/>.
/// </summary>
public static class ApiVersioning
{
    /// <summary>The request and answer header naming the version.</summary>
    public const string Header = "Api-Version";

    /// <summary>The answer header listing every version this host serves.</summary>
    public const string SupportedHeader = "Api-Supported-Versions";

    /// <summary>The refusal of a version this host does not serve.</summary>
    public const string UnsupportedKey = "errors.api.version_unsupported";

    /// <summary>The newest version, answered when a request names none.</summary>
    public const int Current = 1;

    /// <summary>Every version served, oldest first (release 1.0: only the first).</summary>
    public static IReadOnlyList<int> Supported { get; } = [1];

    private static readonly object VersionItem = new();

    /// <summary>The version a request asked for (the current one when it named none); set by <see cref="UseErpApiVersion"/>.</summary>
    public static int RequestedVersion(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(VersionItem, out var v) && v is int version ? version : Current;
    }

    /// <summary>
    /// Reads a header value: null (absent) means the current version; a whole number from the served list is that version; anything
    /// else is not served (returns null through <paramref name="version"/> = 0 and false).
    /// </summary>
    public static bool TryRead(string? headerValue, out int version)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            version = Current;
            return true;
        }

        if (int.TryParse(headerValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var asked) && Supported.Contains(asked))
        {
            version = asked;
            return true;
        }

        version = 0;
        return false;
    }

    /// <summary>Call early in the pipeline, before tenant resolution: a refused version costs no database work.</summary>
    public static IApplicationBuilder UseErpApiVersion(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var supported = string.Join(", ", Supported.Select(v => v.ToString(CultureInfo.InvariantCulture)));
            context.Response.Headers[SupportedHeader] = supported;
            var asked = context.Request.Headers[Header];
            if (asked.Count > 1 || !TryRead(asked.Count == 0 ? null : asked[0], out var version))
            {
                await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: UnsupportedKey, detail: UnsupportedKey,
                    extensions: new Dictionary<string, object?> { ["supported"] = Supported }).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            context.Items[VersionItem] = version;
            context.Response.Headers[Header] = version.ToString(CultureInfo.InvariantCulture);
            await next(context).ConfigureAwait(false);
        });
}
