using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Metadata;
using Microsoft.AspNetCore.Http;

namespace Erp.Kernel.Api.Metadata;

/// <summary>The answer of the <c>…/{id}/uses</c> endpoints: what uses an object, before it is changed or retired (S1.74d2; FR-ADM-NAV-06, R-2192).</summary>
internal static class DependencyAnswers
{
    public static async Task<IResult> UsesAsync(string kind, string permission, Guid id, IDependencies dependencies, IPermissionChecker permissions, CancellationToken cancellationToken) =>
        !await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false) ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "errors.access.forbidden")
            : await dependencies.UsesAsync(kind, id, cancellationToken).ConfigureAwait(false) is { } uses ? Results.Ok(uses)
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "errors.data.not_found");
}
