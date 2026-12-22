using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.SelfService;

/// <summary>
/// The phone's global search (slice S1.71a; FR-HRM-MUX-11; finding 6; CR-185): people (the directory rules), the person's own tasks, requests and documents. Every source is the
/// module's own list, so its permission, data scope, licence and field rules apply; nothing is read that the person could not read in that list. Document content is never searched.
/// </summary>
public interface IMeSearch
{
    Task<PeopleResult> SearchAsync(string? q, CancellationToken cancellationToken);
}

/// <summary>One search hit: the record's id, a line to show, a second line, and the status word (never more than the source list shows).</summary>
public sealed record SearchHit(Guid Id, string Title, string? Detail, string? Status);

/// <summary>The hits of one source (<c>people</c>, <c>tasks</c>, <c>requests</c>, <c>helpdesk</c>, <c>documents</c>, <c>letters</c>).</summary>
public sealed record SearchGroup(string Kind, IReadOnlyList<SearchHit> Items);
