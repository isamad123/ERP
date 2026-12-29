using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Leave;

/// <summary>Filters and page of the person's own leave history for the phone (slice S1.68b item 8). Every field is optional.</summary>
public sealed record MyLeaveRequestsQuery(Guid? EmploymentId, string? Status, Guid? LeaveTypeId, DateOnly? From, DateOnly? To, int? Limit, int? Offset);

/// <summary>
/// The person's own leave for the phone (slice S1.68b Build items 8 and 10; FR-HRM-MOB-50, MOB-52, LVE-01 to -06, MUX-09; R-1070): one summary per screen (balances per type with
/// their unit, what waits for a decision, leave that is about to expire, the year's holidays and the policy in force) and the history of requests with filters. Read only: no
/// business rule is added (MOB-02, GHR-12); applying, changing and cancelling stay the S1.32b endpoints. The employment is always the caller's own; another person's is "not found".
/// </summary>
public interface IMyLeaveService
{
    /// <summary>The summary of the caller's own employment (the one named among their own, else their current one, the primary first).</summary>
    Task<PeopleResult> SummaryAsync(Guid? employmentId, CancellationToken cancellationToken);

    /// <summary>The caller's own requests, newest first, with the filters; each row carries the status chip code and what the person may still do.</summary>
    Task<PeopleResult> RequestsAsync(MyLeaveRequestsQuery query, CancellationToken cancellationToken);
}

/// <summary>The pure rules of the own-leave reads (slice S1.68b): the filters accepted, the page, the chip of a status. No number of its own beyond the page size.</summary>
public static class MyLeaveRules
{
    public const string StatusInvalid = "errors.hrm.leave.my.status_invalid";
    public const string RangeInvalid = "errors.hrm.leave.my.range_invalid";
    public const int DefaultLimit = 20;
    public const int MostLimit = 100;

    /// <summary>The statuses a request can hold (the data design's list).</summary>
    public static readonly IReadOnlyList<string> Statuses = ["draft", "submitted", "approved", "rejected", "cancel_requested", "cancelled"];

    public static bool KnownStatus(string? status) => status is null || Statuses.Contains(status, StringComparer.Ordinal);

    public static int Limit(int? limit) => limit is { } l ? Math.Clamp(l, 1, MostLimit) : DefaultLimit;

    public static int Offset(int? offset) => Math.Max(0, offset ?? 0);

    /// <summary>The filter's range is usable: an end before the start is refused.</summary>
    public static bool RangeOk(DateOnly? from, DateOnly? to) => from is null || to is null || to >= from;

    /// <summary>
    /// The chip a request shows (text and mark on the phone, MUX-05): a waiting request is <c>pending</c>, approved leave whose cancellation waits is
    /// <c>cancel_pending</c>; the others keep their status word.
    /// </summary>
    public static string Chip(string status) => status switch
    {
        "submitted" => "pending",
        "cancel_requested" => "cancel_pending",
        _ => status,
    };

    /// <summary>
    /// What the person may still do with a request, as the web's screens offer (the server checks again on every call): a draft is sent or changed or cancelled; one sent
    /// back for correction (<paramref name="onRoute"/>: it is still with the approvals) is withdrawn there instead of cancelled (CR-230, D4); a waiting one is withdrawn (through the approvals); approved leave in the future is changed or cancelled; nothing else.
    /// </summary>
    public static IReadOnlyList<string> Actions(string status, DateOnly startDate, DateOnly today, bool onRoute = false) => status switch
    {
        "draft" when onRoute => ["submit", "edit", "withdraw"],
        "draft" => ["submit", "edit", "cancel"],
        "submitted" => ["withdraw"],
        "approved" when startDate >= today => ["change", "cancel"],
        "approved" => ["cancel"],
        _ => [],
    };
}
