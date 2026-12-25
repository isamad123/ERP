using System.Security.Claims;
using Erp.Kernel.Contracts.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Api.Access;

/// <summary>
/// The support gate (slice S1.63b, Build items 10 and 11; FR-KRN-TEN-12, finding 7): a request whose token names a support grant (claim <c>sg</c>) is served only
/// while the control plane says the grant is approved, unexpired, unrevoked and for exactly this customer database (checked on every request, so a revoke or the
/// end takes effect at once); only reads (GET, HEAD); never the identity and platform areas, the person's own pages, exports, payslips or any file, reveal or
/// preview; and with exactly the grant's read permissions (salary and restricted fields hidden by the access engine). Every request under a grant, answered or
/// refused, is recorded in the customer's audit log and the platform audit. Call after <c>UseErpTokenTenantCheck</c>.
/// </summary>
public static class SupportGrantGate
{
    /// <summary>Paths a support grant never reaches.</summary>
    public static readonly IReadOnlyList<string> DeniedPrefixes = ["/api/iam", "/api/platform", "/api/itg/exports", "/api/doc/attachments", "/api/hrm/me", "/api/hrm/my", "/api/hrm/payslips", "/api/hrm/cases", "/api/hrm/trails", "/api/hrm/helpdesk", "/api/hrm/assets", "/api/hrm/engagement", "/api/hrm/directory"];

    /// <summary>Path segments a support grant never reaches: files, downloads, reveals, previews and exports (contents outside field security).</summary>
    public static readonly IReadOnlySet<string> DeniedSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "reveal", "file", "files", "content", "download", "export", "exports", "statement", "preview", "print", "sheet", "pdf",
    };

    public static IApplicationBuilder UseErpSupportGrants(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            var claim = context.User.FindFirstValue(SupportGrantCodes.GrantClaim);
            if (claim is null)
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            if (!Guid.TryParse(claim, out var grantId))
            {
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: SupportGrantCodes.ErrorEnded).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            var runtime = context.RequestServices.GetRequiredService<ISupportGrantRuntime>();
            var grant = await runtime.CheckAsync(grantId, context.RequestAborted).ConfigureAwait(false);
            if (grant is null)
            {
                await runtime.RecordRefusedAsync(grantId, context.Request.Method, context.Request.Path.Value ?? string.Empty, CancellationToken.None).ConfigureAwait(false);
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: SupportGrantCodes.ErrorEnded).ExecuteAsync(context).ConfigureAwait(false);
                return;
            }

            var method = context.Request.Method;
            var path = context.Request.Path.Value ?? string.Empty;
            var refusal = !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) ? SupportGrantCodes.ErrorReadOnly
                : !InScope(path) ? SupportGrantCodes.ErrorOutOfScope
                : null;
            var failed = false;
            try
            {
                if (refusal is not null)
                {
                    await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: refusal).ExecuteAsync(context).ConfigureAwait(false);
                    return;
                }

                var permissions = await runtime.PermissionsAsync(grant.Areas, context.RequestAborted).ConfigureAwait(false);
                context.RequestServices.GetRequiredService<SupportGrantContext>().Bind(grant.GrantId, grant.VendorName, grant.ExpiresAt, grant.Areas, permissions);
                await next(context).ConfigureAwait(false);
            }
            catch
            {
                failed = true; // review L7: a request that throws is recorded as the server error it becomes, not as the 200 not yet sent
                throw;
            }
            finally
            {
                await runtime.RecordAsync(grant, method, path, failed ? StatusCodes.Status500InternalServerError : context.Response.StatusCode, CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    /// <summary>A path the grant may read: an API path outside the denied areas (whole segments: <c>/api/hrm/me</c> is not <c>/api/hrm/metrics</c>) without a denied segment.</summary>
    public static bool InScope(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || DeniedPrefixes.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase) || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return !path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(DeniedSegments.Contains);
    }
}
