using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;

namespace Erp.BuildingBlocks.Application.Sync;

/// <summary>
/// An entity a module offers to phones through the delta sync (<c>GET /api/sync/{entity}</c>, slice S1.61b Build item 9; FR-KRN-SYN-02, SYN-05, SYN-11,
/// FR-HRM-API-09). The module answers the rows of its table the signed-in person may hold, in change order; the kernel seals the position in a token, keeps
/// only the declared columns, removes every field the person may not read in full (masked fields too, unless the column allows its masked form) and pages,
/// compresses and resumes. The entity's conflict rule is declared in the module's <c>Access/mobile-commands.json</c>. No entity is registered by the kernel.
/// </summary>
public interface IMobileSyncSource
{
    /// <summary>The entity code, also declared in the module's mobile manifest (for example <c>hrm.my_leave_balances</c>).</summary>
    string Entity { get; }

    /// <summary>The permission the caller needs to sync the entity at all (rows still follow the data scope the source applies).</summary>
    string ReadPermission { get; }

    /// <summary>The field catalogue of the entity's table: field security of a column applies when the column names a field of it.</summary>
    FieldCatalog Catalog { get; }

    /// <summary>The columns a phone receives, by their JSON name; anything else a row carries is dropped.</summary>
    IReadOnlyList<SyncColumn> Columns { get; }

    /// <summary>The most rows a page of this entity may carry (large rows ask for less than <c>itg.sync.page_size</c>); null for the setting.</summary>
    int? MaxPageSize { get; }

    /// <summary>
    /// A short fingerprint of what the person may hold beyond their roles (for example the ids of their team): when it changes, the phone starts the entity again,
    /// so rows that left the scope are dropped. Empty when roles alone decide.
    /// </summary>
    Task<string> ScopeKeyAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// The rows changed after the position (<see cref="SyncQuery.AfterChangedAt"/>, <see cref="SyncQuery.AfterId"/>) in the order (changed at, id), at most
    /// <see cref="SyncQuery.Limit"/>, restricted to the caller's data scope, each with the field access of the roles whose scope covers that row
    /// (<see cref="IFieldAccess.PlanAsync{T}"/>, never a merge across roles). A row's change time must be stamped within <c>itg.sync.settle_seconds</c> of its
    /// commit (short transactions for synced records): the kernel holds the last page's position back by that overlap, so rows may be read again (review S1.61b M1).
    /// </summary>
    Task<IReadOnlyList<SyncSourceRow>> ReadAsync(SyncQuery query, CancellationToken cancellationToken);
}

/// <summary>A column of a sync entity: its JSON name, the field key of the catalogue when field security applies, and whether its masked form may be sent.</summary>
public sealed record SyncColumn(string Name, string? FieldKey = null, bool MaskedAllowed = false);

/// <summary>
/// A page request to a source. <see cref="AfterChangedAt"/> is null for the first page of a fresh start; <see cref="HistoryFrom"/> is the oldest change the
/// customer lets a phone hold (<c>itg.sync.max_age_days</c>, SYN-11): a source of history rows leaves older ones out, a source of reference data ignores it.
/// </summary>
public sealed record SyncQuery(Guid UserId, DateTimeOffset? AfterChangedAt, Guid AfterId, int Limit, DateTimeOffset HistoryFrom);

/// <summary>
/// One row of a source: its id and change time (the position), whether it was removed (a tombstone the phone deletes), its company, its values by JSON name
/// and the field access that applies to it.
/// </summary>
public sealed record SyncSourceRow(Guid Id, DateTimeOffset ChangedAt, bool Removed, Guid? CompanyId, JsonObject? Data, FieldAccessMap Access);

/// <summary>The kernel's shaping of a source row before it leaves the server (FR-KRN-SYN-05: field security before sync; masked fields not synced unless allowed).</summary>
public static class SyncShaping
{
    public static JsonObject Shape(SyncSourceRow row, IMobileSyncSource source)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(source);
        var shaped = new JsonObject();
        if (row.Data is null)
        {
            return shaped;
        }

        foreach (var column in source.Columns)
        {
            if (!row.Data.TryGetPropertyValue(column.Name, out var value))
            {
                continue;
            }

            var level = column.FieldKey is null ? FieldAccessLevel.ReadOnly
                : source.Catalog.Find(column.FieldKey) is null ? FieldAccessLevel.Hidden // a column naming an unknown field is never sent
                : row.Access.Of(column.FieldKey);
            if (level == FieldAccessLevel.Hidden || (level == FieldAccessLevel.Masked && !column.MaskedAllowed))
            {
                continue;
            }

            shaped[column.Name] = level == FieldAccessLevel.Masked ? FieldShaping.Mask(value?.DeepClone()) : value?.DeepClone();
        }

        return shaped;
    }
}
