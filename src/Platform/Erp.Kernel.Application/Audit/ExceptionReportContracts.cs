using Erp.Kernel.Contracts.Audit;

namespace Erp.Kernel.Application.Audit;

/// <summary>
/// One overridden rule as the report shows it (G7, B77, R-3766): when, what in plain words (<see cref="WhatKey"/>, a localization key; null for an event no module describes), what it is about, the warning
/// accepted if it was one, who decided, who asked where that was somebody else, and the reason.
/// </summary>
public sealed record ExceptionItem(
    Guid Id, DateTimeOffset OccurredAt, string EventType, string? WhatKey, IReadOnlyList<string> About, string? Flag, string? DecidedByName, string? RequestedByName, string? Reason)
{
    public static ExceptionItem Of(ExceptionEntry entry, ExceptionAbout? about)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new ExceptionItem(entry.Id, entry.OccurredAt, entry.EventType, about?.WhatKey, about?.About ?? [], about?.Flag, entry.DecidedByName,
            entry.RequestedBy == entry.DecidedBy ? null : entry.RequestedByName, entry.Reason);
    }
}

/// <summary>The exception report of the whole customer (<c>GET /api/aud/exceptions</c>).</summary>
public interface IExceptionReport
{
    Task<AuditPage<ExceptionItem>> ReadAsync(DateTimeOffset? since, DateTimeOffset? until, string? cursor, int limit, CancellationToken cancellationToken);
}
