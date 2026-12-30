using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Separations;

namespace Erp.Hrm.Application.Separations;

/// <summary>
/// The leaver's own exit in one answer for the phone (slice S1.71c, FR-HRM-MOB-150, ONB-14 to -17, R-1743): the resignation and its status, the notice worked out by the server, the exit
/// interview, how far the exit checklist is, how many things are still open by kind and how far the final settlement is. It holds no amount, no title of an open item and no exit answer.
/// </summary>
public interface IMyExitService
{
    /// <summary>The caller's own exit. <paramref name="lastDay"/> asks what the notice would be for that last day (nothing is saved).</summary>
    Task<PeopleResult> SummaryAsync(DateOnly? lastDay, CancellationToken cancellationToken);
}

/// <summary>The pure rules of the leaver's own summary (slice S1.71c).</summary>
public static class MyExitRules
{
    /// <summary>The kind of open item for things waiting for the leaver's own decision.</summary>
    public const string Approvals = "approvals";

    /// <summary>Whether the person sent this separation themselves: a resignation entered with their own user. Everything else was recorded by the company.</summary>
    public static bool SentByPerson(string kind, Guid? createdBy, Guid? person) => kind == SeparationStatuses.Resignation && person is not null && createdBy == person;

    /// <summary>The same for a person with more than one sign-in: sent with any of them (X3, R-3352).</summary>
    public static bool SentByPerson(string kind, Guid? createdBy, IReadOnlyCollection<Guid> users) => kind == SeparationStatuses.Resignation && createdBy is { } by && users.Contains(by);

    /// <summary>
    /// Whether the person may be shown a separation of their own employment: always the resignation they sent themselves; an exit the company recorded only once it was accepted, so one that
    /// still waits for a decision, or was refused, is never first learned from a screen (R-1743, R-1748).
    /// </summary>
    public static bool Shown(bool sentByPerson, string status) => sentByPerson || status is SeparationStatuses.Accepted or SeparationStatuses.Completed;

    /// <summary>
    /// How many things are open by kind, in name order: never a title, a number or an amount. A request somebody else raised about the leaver is left out (<paramref name="requestTitleKey"/>):
    /// the leaver need not know it exists.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, int>> Counts(IEnumerable<SeparationOpenItem> items, string approvalSource, string requestTitleKey)
    {
        ArgumentNullException.ThrowIfNull(items);
        return [.. items.Where(i => i.TitleKey != requestTitleKey).GroupBy(i => Group(i.Source, approvalSource), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, g.Count()))];
    }

    /// <summary>The settlement's state for the leaver: being prepared until it is approved, then approved or paid.</summary>
    public static string Settlement(string status) => status is "approved" or "paid" ? status : "in_preparation";

    private static string Group(string source, string approvalSource) => source == approvalSource ? Approvals : source switch { "asset_custody" => "assets", "field_tasks" => "tasks", _ => source }; // G6: field tasks are tasks to hand over
}
