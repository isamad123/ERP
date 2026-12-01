using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>The resolutions of a flagged employee (slice S1.38a Build item 2).</summary>
public static class PayFlagActions
{
    /// <summary>Leave the employee out of the run with a reason: their result is removed and the totals follow.</summary>
    public const string Exclude = "exclude";

    /// <summary>Put an excluded employee back (they must be eligible); the run is calculated again for them.</summary>
    public const string Include = "include";

    /// <summary>Accept a warning with a reason (an override on the FR-XM-32 exception report); blocking flags are never accepted.</summary>
    public const string Accept = "accept";

    public static IReadOnlyList<string> All { get; } = [Exclude, Include, Accept];
}

/// <summary>
/// Body of <c>POST /api/hrm/pay-runs/{id}/flags/resolve</c>: one action for the listed employees (1 to <see cref="MaxEmployees"/>), the warning it accepts and
/// the reason (required for exclude and accept, at most <see cref="MaxReason"/> characters).
/// </summary>
public sealed record PayFlagResolveRequest(string? Action, IReadOnlyList<Guid>? EmploymentIds, string? Flag, string? Reason)
{
    public const int MaxEmployees = 1000;
    public const int MaxReason = 500;
}

/// <summary>Body of <c>POST /api/hrm/pay-runs/{id}/review</c>: an optional note for the approvers (at most 500 characters).</summary>
public sealed record PayRunReviewRequest(string? Comment = null);

/// <summary>Body of <c>POST /api/hrm/pay-runs/{id}/reopen</c>: why the locked run is reopened (1 to 500 characters; recorded on the run and the exception report).</summary>
public sealed record PayRunReopenRequest(string? Reason)
{
    public const int MaxReason = 500;
}

/// <summary>
/// The stages of a run after its approval (slice S1.38b Build items 6 to 8; FR-HRM-PAY-10, -14, -30, -33, FR-XM-05, -26, -27, -32): lock and finalize, the reopen
/// request (held for a second person) and close. Every action needs its permission and the run in the caller's data scope.
/// </summary>
public interface IPayRunFinalizeService
{
    /// <summary>
    /// <c>approved</c> to <c>locked</c>: refused without the company's payroll go-live; when a result changed since the approval or a blocking flag is found
    /// again (a payout account ended, a payment elsewhere) the run goes back to <c>calculated</c> with its flags and the answer is a refusal. Locking posts the
    /// loan recoveries and publishes <c>hrm.pay_run.finalized</c> with the totals, in one transaction.
    /// </summary>
    Task<PeopleResult> LockAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>
    /// Asks to reopen a locked run with a reason (FR-HRM-PAY-14): held for a second person who holds the reopen permission; refused once a payment line exists,
    /// the run was posted or its lock recovered loan installments (then the correction is an adjustment or an off-cycle run, FR-XM-27).
    /// </summary>
    Task<PeopleResult> ReopenAsync(Guid runId, PayRunReopenRequest request, CancellationToken cancellationToken);

    /// <summary>Closes a paid (and, with <c>hrm.pay.journal_required</c>, posted) run; the regular run closes its pay period and opens the next one.</summary>
    Task<PeopleResult> CloseAsync(Guid runId, CancellationToken cancellationToken);
}

/// <summary>
/// The stages of a calculated payroll run before its lock (slice S1.38a Build items 1 to 5; FR-HRM-PAY-10 to -13, BR-10, FR-XM-32, GHR-06): validation and its
/// flags, their resolution, the variance report against an earlier run, review and the approval request. Every action needs its permission and the run in
/// the caller's data scope; amounts need the salary field class.
/// </summary>
public interface IPayRunStageService
{
    /// <summary>
    /// Works out every employee's flags (status <c>calculated</c> or <c>validated</c>) and saves them; the run becomes <c>validated</c> when no blocking flag is left,
    /// else it stays <c>calculated</c> and the answer lists the blocking flags (200 either way, <c>passed</c> says which).
    /// </summary>
    Task<PeopleResult> ValidateAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>The run's flagged and excluded employees (open, accepted and blocking flags) inside the caller's scope, with counts by flag.</summary>
    Task<PeopleResult> FlagsAsync(Guid runId, string? flag, CancellationToken cancellationToken);

    /// <summary>Excludes, puts back or accepts a warning of the listed employees (all or none).</summary>
    Task<PeopleResult> ResolveAsync(Guid runId, PayFlagResolveRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// The variance report (FR-HRM-PAY-12): by employee and component, current and earlier amounts, the difference, the percent and the cause, with the result
    /// ids of both runs for the trace. The earlier run is <paramref name="compareTo"/> (a locked or later run of the company) or the previous regular run of the
    /// pay group that is locked or later (ruling Q8). Largest changes first, at most <paramref name="limit"/> employees (1 to 1000, default 200), or one employment.
    /// </summary>
    Task<PeopleResult> VarianceAsync(Guid runId, Guid? compareTo, Guid? employmentId, int? limit, CancellationToken cancellationToken);

    /// <summary>
    /// <c>validated</c> to <c>in_review</c>: fixes the review document (totals, counts, flags, variance) and sends the run for approval (document type
    /// <c>hrm.pay_run</c>); the people who calculated, validated or resolved its flags never approve it (FR-XM-32).
    /// </summary>
    Task<PeopleResult> ReviewAsync(Guid runId, PayRunReviewRequest request, CancellationToken cancellationToken);

    /// <summary>The run's last review document with its hash and the approval request.</summary>
    Task<PeopleResult> ReviewDocumentAsync(Guid runId, CancellationToken cancellationToken);
}

/// <summary>A journal file answer: the refusal, or the file.</summary>
public sealed record PayJournalFileAnswer(PeopleResult? Refusal, Erp.Kernel.Contracts.Itg.JournalFileContent? File);

/// <summary>
/// The payroll journal export (slice S1.45, FR-HRM-PAY-30, FR-XM-27; D-43: files for the customer's accounting package, never a ledger). Every call checks its permission
/// (<c>hrm.pay.journal.*</c>) and that the company is in the caller's data scope. Reads and exports of any company's waiting accounting events (run totals, loan payouts,
/// repayments outside payroll, approved claims); the run calls are the same for the events of one run and mark the run posted after the export.
/// </summary>
public interface IPayJournalService
{
    Task<PeopleResult> WaitingAsync(Guid companyId, CancellationToken cancellationToken);

    Task<PeopleResult> PreviewAsync(Guid companyId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken);

    Task<PeopleResult> ExportAsync(Guid companyId, IReadOnlyList<Guid> eventIds, string? format, CancellationToken cancellationToken);

    Task<PeopleResult> HistoryAsync(Guid companyId, int limit, CancellationToken cancellationToken);

    Task<PayJournalFileAnswer> FileAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken);

    Task<PeopleResult> ReverseAsync(Guid companyId, Guid eventId, CancellationToken cancellationToken);

    /// <summary>The accounting events of one run (every version) with the preview of those waiting.</summary>
    Task<PeopleResult> RunAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>Exports the run's waiting events and marks the run posted (<c>IPayRunStages.MarkPostedAsync</c>); the same call again finds the same file.</summary>
    Task<PeopleResult> ExportRunAsync(Guid runId, string? format, CancellationToken cancellationToken);
}
