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

    /// <summary>
    /// The columns of the table that the address in progress leaves out for this caller and a person types (R-3198), a phone's closed ones included. A service that writes a new version of a row takes them from
    /// the row before it when they are not sent, and then calls <see cref="KeepUnseenAsync{T}"/>.
    /// </summary>
    public static async ValueTask<IReadOnlySet<string>> UnseenAsync(this DbContext context, string table, CancellationToken cancellationToken)
    {
        if (context.PhoneClosure() is not { Deciding: false } phone)
        {
            return System.Collections.Frozen.FrozenSet<string>.Empty;
        }

        var closed = await phone.ClosedAsync(table, cancellationToken).ConfigureAwait(false);
        return phone.LeftOut.TryGetValue(table, out var left) ? closed.Concat(left).ToHashSet(StringComparer.Ordinal) : closed.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Refuses a new version that changes or empties a value the caller was not shown (R-3198). The save guard sees a changed row by itself; a new row that takes the place of another it cannot tell from a first
    /// one, so every service that writes one says so here, before it adds the row (test <c>PlainFigureTests</c>).
    /// </summary>
    public static async ValueTask KeepUnseenAsync<T>(this DbContext context, string table, T before, T after, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(context);
        var unseen = await context.UnseenAsync(table, cancellationToken).ConfigureAwait(false);
        if (unseen.Count > 0 && context.Model.FindEntityType(typeof(T))!.GetProperties()
            .Any(p => p.PropertyInfo is { } property && unseen.Contains(p.GetColumnName()) && !Same(property.GetValue(before), property.GetValue(after))))
        {
            throw new HiddenPayChangedException();
        }
    }

    private static bool Same(object? now, object? before) =>
        now is System.Text.Json.JsonDocument n && before is System.Text.Json.JsonDocument b ? System.Text.Json.JsonElement.DeepEquals(n.RootElement, b.RootElement) : FieldShaping.Same(now, before);
}
