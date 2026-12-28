using Erp.BuildingBlocks.Application.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.BuildingBlocks.Infrastructure.Persistence;

/// <summary>What the caller of the request in progress may not see, for code that holds only the database context (R-3190, R-3202).</summary>
public static class PhoneFields
{
    /// <summary>The closure of the request the context belongs to; null in a host without the access engine.</summary>
    public static IPhoneFieldClosure? PhoneClosure(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<IPhoneFieldClosure>();
    }

    /// <summary>
    /// Whether the customer classed the field and the caller of this request may not read it on every row of the company (R-3190, R-3202), the phone's check included. False in a host without the access engine.
    /// </summary>
    public static async ValueTask<bool> ClosedToCallerAsync(this DbContext context, FieldCatalog catalog, bool isScoped, string field, Guid companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<IFieldAccess>() is { } fields
            && (await fields.ClosedAsync(catalog, isScoped, companyId, cancellationToken).ConfigureAwait(false)).Contains(field);
    }
}
