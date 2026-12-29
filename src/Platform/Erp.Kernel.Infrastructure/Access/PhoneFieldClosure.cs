using System.Text.Json;
using Erp.BuildingBlocks.Application.Audit;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Kernel.Contracts.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// <see cref="IPhoneFieldClosure"/> of one request (R-3190). The gate is asked once, and only when the customer made a field of the table pay; it answers yes to everything that is not a phone's session.
/// </summary>
public sealed class PhoneFieldClosure(IDeviceSessionGate? gate = null) : IPhoneFieldClosure
{
    private Task<DeviceGateResult>? _check;

    public bool Closed { get; private set; }

    public bool Deciding { get; set; }

    public IDictionary<string, IReadOnlyCollection<string>> LeftOut { get; } = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);

    public async ValueTask<IReadOnlyCollection<string>> ClosedAsync(string resource, CancellationToken cancellationToken)
    {
        if (gate is null || FieldClassOverlay.Current is not { IsEmpty: false } overlay || overlay.PayKeys(resource) is not { Count: > 0 } keys)
        {
            return [];
        }

        if ((await (_check ??= gate.CheckAsync(MobileCodes.PayFunction, cancellationToken)).ConfigureAwait(false)).Allowed)
        {
            return [];
        }

        Closed = true;
        return keys;
    }
}

/// <summary>
/// The last line behind the field rules (R-3190): a page leaves a hidden value out, so a phone may send the record back without it. A service that asks the field rules refuses that itself; whatever a service
/// does, no save of such a phone changes or empties a stored value it was not shown. The same holds for what an address left out for a caller who may not read it (R-3202).
/// </summary>
public sealed class HiddenPayInterceptor(AuditCatalog catalog) : SaveChangesInterceptor
{
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is not { } context || FieldClassOverlay.Current is not { IsEmpty: false }
            || context.PhoneClosure() is not { Deciding: false } phone)
        {
            return result;
        }

        foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State == EntityState.Modified).ToList())
        {
            if (catalog.Find(entry.Metadata.ClrType)?.Table is { } table && await ClosedAsync(phone, table, cancellationToken).ConfigureAwait(false) is { Count: > 0 } closed && Changes(entry, closed))
            {
                throw new HiddenPayChangedException();
            }
        }

        return result;
    }

    private static async ValueTask<IReadOnlyCollection<string>> ClosedAsync(IPhoneFieldClosure phone, string table, CancellationToken cancellationToken)
    {
        var closed = await phone.ClosedAsync(table, cancellationToken).ConfigureAwait(false);
        return phone.LeftOut.TryGetValue(table, out var left) ? [.. closed, .. left] : closed;
    }

    private static bool Changes(EntityEntry entry, IReadOnlyCollection<string> closed)
    {
        foreach (var property in entry.Properties)
        {
            var column = property.Metadata.GetColumnName();
            if (closed.Contains(column, StringComparer.Ordinal) && !Same(property.CurrentValue, property.OriginalValue))
            {
                return true;
            }

            if (column == "custom" && closed.Any(k => k.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal)
                && Text(property.OriginalValue, k[FieldAccessMap.CustomPrefix.Length..]) != Text(property.CurrentValue, k[FieldAccessMap.CustomPrefix.Length..])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Same(object? now, object? before) =>
        now is JsonDocument n && before is JsonDocument b ? JsonElement.DeepEquals(n.RootElement, b.RootElement) : FieldShaping.Same(now, before);

    private static string? Text(object? custom, string key) =>
        custom is JsonDocument { RootElement: { ValueKind: JsonValueKind.Object } root } && root.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetRawText() : null;
}
