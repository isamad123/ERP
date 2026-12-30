using System.Data.Common;

namespace Erp.Kernel.Contracts.Access;

/// <summary>
/// A business module's change to hold for a second person (maker-checker, FR-KRN-IAM-14; slice S1.20a, CR-076 S1.20a detail d):
/// its kind (for example <c>hrm.person.merge</c>), the record it is about and what to apply, as the module's own JSON.
/// </summary>
/// <param name="Kind">The change kind; a registered <see cref="IHeldChangeHandler"/> with this kind applies it on approval.</param>
/// <param name="SubjectType">The table of the record (for example <c>hrm.persons</c>).</param>
/// <param name="SubjectId">The record.</param>
/// <param name="Payload">What to apply, as a JSON object the module's handler reads back.</param>
/// <param name="Reason">The requester's reason, shown to the approver.</param>
public sealed record HeldChangeRequest(string Kind, string SubjectType, Guid SubjectId, string Payload, string? Reason);

/// <summary>
/// A pending held change as the handler sees it when it is checked, described or applied. <paramref name="RequestedAt"/>, <paramref name="Status"/> and, for a change that ended by age,
/// <paramref name="EndedAt"/> are given by <see cref="IHeldChanges.ContentAsync"/> only (additive, G1).
/// </summary>
public sealed record HeldChange(Guid RequestId, string Kind, Guid RequestedBy, string Payload, string? Reason, DateTimeOffset? RequestedAt = null, string? Status = null, DateTimeOffset? EndedAt = null);

/// <summary>A refusal of a held change: a localization key, and whether it is a permission refusal (403) rather than a rule (400).</summary>
public sealed record HeldChangeProblem(string ErrorKey, bool Forbidden = false);

/// <summary>
/// One line of "what will change" in the approvals inbox (slice S1.12d): <see cref="Label"/> is a localization key; the value is
/// <see cref="Text"/>, <see cref="Date"/>, <see cref="Names"/> (a name in each language) or <see cref="Items"/>, as
/// <see cref="Type"/> says (<c>text</c>, <c>date</c>, <c>names</c>, <c>items</c>, <c>key</c>).
/// </summary>
public sealed record HeldChangeDetail(string Label, string Type, string? Text = null, DateOnly? Date = null, IReadOnlyDictionary<string, string>? Names = null, IReadOnlyList<string>? Items = null);

/// <summary>
/// What a held change is about (by name in each language) and what it changes. A handler shows an amount or another protected value only to a reader whose field rules open it for the very
/// record or person it belongs to, and names what it showed in <paramref name="Shown"/> (S1.92, R-2656).
/// </summary>
public sealed record HeldChangeDescription(IReadOnlyDictionary<string, string>? Subject, IReadOnlyList<HeldChangeDetail> Details, Guid? VersionId = null, IReadOnlyList<HeldChangeShown>? Shown = null);

/// <summary>Protected values a description holds, for the access log: the kernel writes one row for each before it answers (S1.92, R-2656; FR-KRN-AUD-02). Field names only, never a value.</summary>
public sealed record HeldChangeShown(string Resource, Guid? EntityId, IReadOnlyList<string> Fields, int Rows = 1);

/// <summary>A change of one record that still waits for its second person: the request, when it was asked for and whether the signed-in person asked for it. No content (S1.21a, R-233).</summary>
public sealed record PendingHeldChange(Guid RequestId, DateTimeOffset RequestedAt, bool Mine);

/// <summary>
/// The last change of one kind asked for about one record, whatever became of it (additive, slice G4, CR-250). <paramref name="Status"/> is <c>pending</c>, <c>approved</c>, <c>rejected</c>,
/// <c>expired</c> (also when its time is over and the daily job has not been there yet) or <c>withdrawn</c>. <paramref name="Reason"/> is the decision's reason once a second person gave one,
/// else the reason it was asked for. The payload is the module's own.
/// </summary>
public sealed record HeldChangeRecord(Guid RequestId, Guid RequestedBy, string Status, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt, DateTimeOffset? DecidedAt, string? Reason, string Payload);

/// <summary>
/// A change of the whole customer asked for while nobody else could decide it for all companies (review S1.94, R-2980): it is refused at once (400) instead of waiting for ever.
/// <see cref="Exception.Message"/> is the localization key, which says what to do. Raised by <see cref="IHeldChanges.SubmitAsync"/>; the caller's transaction must not commit.
/// </summary>
public sealed class NobodyElseDecidesException(string errorKey) : Exception(errorKey);

/// <summary>Holds a module's change for a second person (the kernel's maker-checker requests).</summary>
public interface IHeldChanges
{
    /// <summary>
    /// The changes of <paramref name="kind"/> still waiting for a decision on one record, oldest first, without their content (so a screen can say
    /// "a change is waiting for approval", R-233). The caller has already checked that the signed-in person may read the record.
    /// </summary>
    Task<IReadOnlyList<PendingHeldChange>> PendingAsync(string kind, Guid subjectId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the change as a pending request in the caller's open transaction (so it is held only if the caller commits) and
    /// raises <c>iam.maker_checker_requested</c>. Returns the request id. A handler for the kind must be registered.
    /// </summary>
    Task<Guid> SubmitAsync(HeldChangeRequest request, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Ends a request nobody decided yet because what it belongs to is no longer going to happen (additive; G15, R-3572): it applies nothing, reads <c>expired</c> and leaves the inbox, in the caller's open
    /// transaction. A request that was decided meanwhile stays as it is. The caller has decided that it may end it.
    /// </summary>
    Task EndAsync(Guid requestId, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// The changes of <paramref name="kind"/> on one record that nobody has decided, oldest first, with what the module stored (additive, G1, CR-231): those still waiting (<c>pending</c>), those that
    /// ended by age (<c>expired</c>), and whatever was asked for on the record after one of these ended, in every state, so the module sees whether it was asked again. For the module's own rules, so
    /// that nothing undecided is overlooked (a payroll run is not locked while an entry of its period waits). Never an answer to a person: what a request holds is shown only through its handler's description.
    /// </summary>
    Task<IReadOnlyList<HeldChange>> ContentAsync(string kind, Guid subjectId, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces what a request holds, only inside the transaction that submitted it through this same service, so nobody can have looked at it yet (additive, G1, CR-231: the rows of an imported file
    /// become one request to look through instead of one for each row). False, and nothing changed, for any other request.
    /// </summary>
    Task<bool> AmendAsync(Guid requestId, string payload, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Takes back a change of one of <paramref name="kinds"/> that waits or ended by age; only the person who asked for it can, and only while nobody decided (additive, G1, CR-231). False when there is none such.
    /// Raises <c>iam.maker_checker_withdrawn</c>. The caller has already checked the module's own permission.
    /// </summary>
    Task<bool> WithdrawAsync(IReadOnlyCollection<string> kinds, Guid requestId, CancellationToken cancellationToken);

    /// <summary>The last change of <paramref name="kind"/> asked for about one record, or null (G4). The caller has already checked that the signed-in person may know of it. With a transaction it is read in it, so a caller that holds the record's lock sees the request made just before. <paramref name="requestedBy"/> narrows it to what one sign-in asked for (R-3711).</summary>
    Task<HeldChangeRecord?> LatestAsync(string kind, Guid subjectId, CancellationToken cancellationToken, DbTransaction? transaction = null, Guid? requestedBy = null);

    /// <summary>
    /// Takes back a waiting change in the caller's open transaction (G4) and raises <c>iam.maker_checker_withdrawn</c>. False, and nothing is written, unless it is of <paramref name="kind"/> about
    /// <paramref name="subjectId"/>, was asked for by the signed-in person and still waits: a decision made at the same moment wins.
    /// </summary>
    Task<bool> WithdrawAsync(string kind, Guid subjectId, Guid requestId, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// A business module's handler of one kind of held change. The kernel's approval checks the request (pending, not expired, not
/// decided by the person who asked: FR-XM-32) and that the approver holds <see cref="ApprovePermission"/>; the handler checks its own
/// rules and the approver's data scope, then applies the change in the approval's transaction. Rejecting needs the same permission.
/// </summary>
public interface IHeldChangeHandler
{
    string Kind { get; }

    /// <summary>The permission an approver (and a rejecter) of this kind must hold, instead of <c>iam.maker_checker.approve</c>.</summary>
    string ApprovePermission { get; }

    /// <summary>
    /// True when the signed-in caller may see this change at all (its records are inside their data scope; review S1.20a finding
    /// 2). Otherwise the inbox does not offer it to them and approve and reject answer as if it did not exist.
    /// </summary>
    Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>The refusal approving would give now, or null. Runs in a transaction that is rolled back.</summary>
    Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>Checks again and applies the change in the approval's transaction; a refusal leaves everything as it was.</summary>
    Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>
    /// The refusal rejecting would give the signed-in caller, or null (the default: whoever may see the change and holds <see cref="ApprovePermission"/> may reject it). For a change
    /// about the decider themselves, who then decides neither way (additive, review S1.81 L3, R-1997). Runs in the rejection's transaction.
    /// </summary>
    Task<HeldChangeProblem?> CheckRejectAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => Task.FromResult<HeldChangeProblem?>(null);

    /// <summary>
    /// Who is told of the answer: whoever asked (the default), or the person the change is about when the sign-in that asked is no longer theirs (additive, R-3711). The event of the decision carries it as
    /// <c>told</c>, with <c>told_as</c> <c>requester</c> or <c>subject</c>.
    /// </summary>
    Task<Guid> ToldAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => Task.FromResult((change ?? throw new ArgumentNullException(nameof(change))).RequestedBy);

    /// <summary>The change in plain words for the approvals inbox.</summary>
    Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// For a handler (<see cref="IHeldChangeHandler"/>) whose changes wait as long as what they belong to is open, whatever <c>iam.maker_checker.expiry_days</c> says (additive, G1, R-3612): the subject of
/// such a change is that record, for example a pay period. Once it is closed the change ends by age like any other, and the module tells the person who asked.
/// </summary>
public interface IHeldUntilClosed
{
    /// <summary>Those of <paramref name="subjectIds"/> that are closed, or no longer there: only their changes may end by age.</summary>
    Task<IReadOnlySet<Guid>> ClosedAsync(IReadOnlyCollection<Guid> subjectIds, DbTransaction transaction, CancellationToken cancellationToken);

    /// <summary>A change ended by age, decided by nobody; in the transaction that ends it, so the word to the person who asked for it and the end are one.</summary>
    Task EndedAsync(HeldChange change, Guid subjectId, DbTransaction transaction, CancellationToken cancellationToken);
}
