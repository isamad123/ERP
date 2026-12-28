using Erp.BuildingBlocks.Application.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.BuildingBlocks.Infrastructure.Persistence;

/// <summary>What the phone of the request in progress may not see yet, for code that holds only the database context (R-3190).</summary>
public static class PhoneFields
{
    /// <summary>The closure of the request the context belongs to; null in a host without the access engine.</summary>
    public static IPhoneFieldClosure? PhoneClosure(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<IPhoneFieldClosure>();
    }

    /// <summary>Whether the field is hidden from the phone of this request because the customer made it pay.</summary>
    public static async ValueTask<bool> HiddenOnPhoneAsync(this DbContext context, string resource, string field, CancellationToken cancellationToken) =>
        context.PhoneClosure() is { } phone && (await phone.ClosedAsync(resource, cancellationToken).ConfigureAwait(false)).Contains(field, StringComparer.Ordinal);
}
