using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace Erp.Host.Api;

/// <summary>
/// The web application served by the API host (slice S1.12a, Build item 8, ruling Q2): same address as the API, so the
/// customer is found from the host name and the sign-in cookies stay on it. Setting <c>Web:Root</c> names the folder of
/// the production build (<c>web/apps/web/dist</c>); without it the host serves the API only. A GET or HEAD for any other
/// path that is not <c>/api</c> answers <c>index.html</c>, so deep links work. Every answer, API ones included, carries the
/// security headers: a content security policy that allows only the host's own scripts, styles, fonts and connections, no
/// framing, no referrer, no content sniffing (spec 13 FR-UX-PRF-02: nothing is fetched from another host).
/// </summary>
public static class WebHosting
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; " +
        "object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>The build folder from <c>Web:Root</c> when it holds an <c>index.html</c>, else null (API only).</summary>
    public static string? Root(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var root = config["Web:Root"];
        return root is { Length: > 0 } && File.Exists(Path.Combine(root, "index.html")) ? Path.GetFullPath(root) : null;
    }

    /// <summary>True for a request the web application answers: GET or HEAD outside <c>/api</c> and <c>/health</c>.</summary>
    public static bool IsWebRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var path = context.Request.Path;
        return (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Security headers on every answer; call first in the pipeline.</summary>
    public static IApplicationBuilder UseErpSecurityHeaders(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers["Content-Security-Policy"] = context.Items.TryGetValue(MapTileOrigin.ItemKey, out var tiles) && tiles is string origin
                    ? MapTileOrigin.Policy(ContentSecurityPolicy, origin)
                    : ContentSecurityPolicy;
                headers["X-Content-Type-Options"] = "nosniff";
                headers["X-Frame-Options"] = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                if (context.Request.IsHttps)
                {
                    headers["Strict-Transport-Security"] = "max-age=31536000";
                }

                return Task.CompletedTask;
            });
            return next(context);
        });

    /// <summary>
    /// The public anonymous-report page of a customer's host (slice S1.72e; FR-HRM-ERL-03, finding 5; threat model <c>docs/security/employee-relations-threat-model.md</c>).
    /// It is a page of its own (<c>report.html</c>), never the application's: the application restores the browser's signed-in session when it loads, which would write
    /// the reporter's own session, time and address next to their report. It is never cached and never indexed.
    /// </summary>
    public const string ReportPagePath = "/report";

    /// <summary>
    /// True for the anonymous-report page's address and everything typed after it that does not make another word (review S1.72 part e L2): a slash, a full stop or a space copied
    /// from a notice, or the file name. The application must not answer those, because it would use the reporter's own sign-in moments before the report.
    /// </summary>
    public static bool IsReportPage(PathString path) =>
        path.Value is { } value && value.StartsWith(ReportPagePath, StringComparison.OrdinalIgnoreCase)
        && (value.Length == ReportPagePath.Length || !(char.IsLetterOrDigit(value[ReportPagePath.Length]) || value[ReportPagePath.Length] is '-' or '_'));

    private static async Task SendReportPageAsync(HttpContext context, IFileInfo page)
    {
        var headers = context.Response.Headers;
        headers[HeaderNames.CacheControl] = "no-store";
        headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        if (!page.Exists)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound; // never the application's page instead: it would restore a session
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = page.Length;
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.SendFileAsync(page, context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Serves the build's files and answers <c>index.html</c> for other web paths. Call after tenant resolution (an unknown
    /// host has already been answered 404) and before authentication; it only acts on requests no endpoint matched.
    /// </summary>
    public static IApplicationBuilder UseErpWebApplication(this IApplicationBuilder app, string root)
    {
        ArgumentNullException.ThrowIfNull(app);
        var files = new PhysicalFileProvider(root);

        // Slice S1.17a: each page only on its own hosts. The console's page is never served on a customer's host, nor the customer
        // application's page on a console host, even when asked for by file name (the shared assets carry no data).
        app.Use(async (context, next) =>
        {
            var console = Erp.Kernel.Api.ControlPlane.Tenancy.TenantResolution.IsConsoleRequest(context);
            var path = context.Request.Path;
            if ((!console && path.Equals("/platform.html", StringComparison.OrdinalIgnoreCase))
                || (console && (path.Equals("/index.html", StringComparison.OrdinalIgnoreCase) || IsReportPage(path))))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            // Slice S1.72e: the anonymous-report page is a page of its own (see ReportPagePath).
            if (IsReportPage(path) && IsWebRequest(context))
            {
                await SendReportPageAsync(context, files.GetFileInfo("report.html")).ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = new FileExtensionContentTypeProvider(),
            OnPrepareResponse = c =>
            {
                // Built files carry a content hash in their name, so they never change; the page itself is always checked.
                c.Context.Response.Headers[HeaderNames.CacheControl] = c.Context.Request.Path.StartsWithSegments("/assets", StringComparison.Ordinal)
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });
        var customerPage = files.GetFileInfo("index.html");
        var consolePage = files.GetFileInfo("platform.html"); // slice S1.17a: the vendor console's own page, on platform host names only
        return app.Use(async (context, next) =>
        {
            if (context.GetEndpoint() is not null || !IsWebRequest(context) || Path.HasExtension(context.Request.Path.Value))
            {
                await next(context).ConfigureAwait(false); // a missing file with an extension stays 404, not the page
                return;
            }

            var console = Erp.Kernel.Api.ControlPlane.Tenancy.TenantResolution.IsConsoleRequest(context);
            var index = console ? consolePage : customerPage;
            if (!index.Exists)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (!console)
            {
                await MapTileOrigin.AllowAsync(context).ConfigureAwait(false); // S1.64a: the customer's map tile host, when one is set
            }

            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            if (HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.ContentLength = index.Length;
                return;
            }

            await context.Response.SendFileAsync(index, context.RequestAborted).ConfigureAwait(false);
        });
    }
}

/// <summary>
/// The customer's map tile host in the content security policy (slice S1.64a, FR-KRN-GEO-02, finding 7): no tile provider is built in and nothing is fetched from another
/// host by default; when the kernel setting <c>cfg.map.tile_url</c> names one, the customer application's page lets images load from that https origin only.
/// </summary>
public static class MapTileOrigin
{
    public const string ItemKey = "erp.csp.map_tiles";
    public const string SettingKey = "cfg.map.tile_url";

    /// <summary>The https origin of a tile address (<c>https://host[:port]</c>), or null when it is empty or not a plain https address.</summary>
    public static string? Of(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Replace("{z}", "0", StringComparison.Ordinal).Replace("{x}", "0", StringComparison.Ordinal).Replace("{y}", "0", StringComparison.Ordinal), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || uri.HostNameType != UriHostNameType.Dns
            || !uri.Host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
        {
            return null;
        }

        return uri.IsDefaultPort ? "https://" + uri.Host : "https://" + uri.Host + ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The policy with the origin added to <c>img-src</c>.</summary>
    public static string Policy(string policy, string origin)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return policy.Replace("img-src 'self' data:;", "img-src 'self' data: " + origin + ";", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads the customer's tile address for the page about to be served. A page request binds no customer (S1.12a), so the one
    /// setting row is read from the customer's database named by tenant resolution; no address, or a failed read, keeps the plain policy.
    /// </summary>
    public static async Task AllowAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Items.TryGetValue(Erp.Kernel.Api.ControlPlane.Tenancy.TenantResolution.WebTenantItem, out var item)
            || item is not Erp.Kernel.Application.ControlPlane.Tenancy.ResolvedTenant tenant
            || context.RequestServices.GetService(typeof(Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDataSourceFactory)) is not Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDataSourceFactory factory)
        {
            return;
        }

        try
        {
            var source = await factory.GetAsync(tenant, context.RequestAborted).ConfigureAwait(false);
            await using var command = source.CreateCommand("""
                select value #>> '{}' from cfg.setting_values
                where setting_key = $1 and layer in ('tenant', 'pack') and scope_id is null and jsonb_typeof(value) = 'string'
                order by case layer when 'tenant' then 0 else 1 end limit 1
                """);
            var key = command.CreateParameter();
            key.Value = SettingKey;
            command.Parameters.Add(key);
            if (Of(await command.ExecuteScalarAsync(context.RequestAborted).ConfigureAwait(false) as string) is { } origin)
            {
                context.Items[ItemKey] = origin;
            }
        }
        catch (System.Data.Common.DbException)
        {
            // The customer's database did not answer: the page still loads with the plain policy (it reports the outage itself).
        }
        catch (InvalidOperationException)
        {
            // No data source for this customer in this host: the plain policy applies.
        }
    }
}
