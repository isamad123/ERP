using Erp.Kernel.Application.ControlPlane.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Erp.Kernel.Api.ControlPlane.Tenancy;

/// <summary>
/// <c>GET /.well-known/erp-domain/{token}</c> (S1.74a-r1, FR-KRN-TEN-08, R-1254): served before tenant resolution on any host, because a pending custom domain is
/// not resolved to its customer yet. It answers the token as plain text when it is the token of a pending domain, and 404 otherwise; it carries no customer
/// data and changes nothing. Reviewed tenant-free endpoint (isolation suite <c>EndpointInventory.TenantFree</c>).
/// </summary>
public static class DomainCheckEndpoints
{
    public const string PathPrefix = "/.well-known/erp-domain";

    public static IEndpointRouteBuilder MapDomainCheckEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet(PathPrefix + "/{token}", async (string token, IDomainCheck check, CancellationToken ct) =>
                await check.IsPendingTokenAsync(token, ct).ConfigureAwait(false) ? Results.Text(token, "text/plain") : Results.NotFound())
            .AllowAnonymous().ExcludeFromDescription();
        return app;
    }
}
