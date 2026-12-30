using System.Text.Json;

namespace Erp.Kernel.Contracts.Audit;

/// <summary>
/// A decision that overrode a rule (FR-XM-32; G7, B77, R-3766): a security event whose details say <c>kind = override</c>. Who decided is the event's actor; who asked is <c>requested_by</c> of the
/// details, where somebody else asked. <paramref name="Position"/> is the cursor of the entry: reading on from it gives the ones after it.
/// </summary>
public sealed record ExceptionEntry(
    Guid Id, DateTimeOffset OccurredAt, string EventType, Guid? DecidedBy, string? DecidedByName, Guid? RequestedBy, string? RequestedByName, string? Reason, JsonElement Details, string Position);

/// <summary>
/// What a module says about one of its entries: the plain words of the event (a localization key), what it is about (numbers and codes a person reads, never a name or an amount) and the warning
/// that was accepted, if it was one.
/// </summary>
public sealed record ExceptionAbout(string WhatKey, IReadOnlyList<string> About, string? Flag = null);

/// <summary>The entries asked for: only of these event types (all when null), of a period (the end is not included), the newest first, from a position on.</summary>
public sealed record ExceptionLogQuery(IReadOnlyCollection<string>? EventTypes, DateTimeOffset? From, DateTimeOffset? To, string? After, int Limit);

/// <summary>Reads the overridden rules for a module's own report (R-3766). It asks no permission and knows no company: the module limits the answer to the records its reader may see.</summary>
public interface IExceptionLog
{
    Task<IReadOnlyList<ExceptionEntry>> ReadAsync(ExceptionLogQuery query, CancellationToken cancellationToken);
}

/// <summary>A module puts its own entries in plain words for the exception report. An entry no module describes is shown by its event type.</summary>
public interface IExceptionDescriber
{
    /// <summary>The event types the module writes.</summary>
    IReadOnlyCollection<string> EventTypes { get; }

    Task<IReadOnlyDictionary<Guid, ExceptionAbout>> DescribeAsync(IReadOnlyList<ExceptionEntry> entries, CancellationToken cancellationToken);
}
