using System.Data.Common;

namespace Erp.Hrm.Contracts.Expenses;

/// <summary>
/// Permissions of expense claims (slice S1.42, CR-098; FR-HRM-EXP-02, EXP-03, GHR-06, FR-XM-32). The generated writes of <c>hrm.expense_claims</c> and
/// <c>hrm.expense_claim_lines</c> are closed: the claim service writes them and the workflow decides them. Who a claim may be made for is the role's
/// data scope (an employee for themselves, a manager for their team, HR for the company); a claim made for another person records the acting user.
/// Reads stay the generated <c>&lt;table&gt;.read</c>; categories and exchange rates stay generated master data.
/// </summary>
public static class ExpensePermissions
{
    /// <summary>Make, change, submit and cancel claims (inside the data scope of the grant).</summary>
    public const string Create = "hrm.expense_claims.create";

    /// <summary>Record the decision on each line of a claim waiting for the caller's approval (the approval task itself decides the claim). Sensitive.</summary>
    public const string Decide = "hrm.expense_claims.decide";

    public const string Read = "hrm.expense_claims.read";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Create, Decide, CardStatementPermissions.Manage, .. TravelPermissions.HandWritten];
}

/// <summary>Permission of the corporate card statements (slice S1.75d, FR-HRM-EXP-08); the reads are generated.</summary>
public static class CardStatementPermissions
{
    /// <summary>Import statements and match, unmatch or ignore their transactions. Sensitive.</summary>
    public const string Manage = "hrm.card_statements.manage";
}

/// <summary>
/// Permissions of travel requests and their advances (slice S1.75d, FR-HRM-EXP-04, FR-XM-32). The generated writes are closed; reads stay the generated <c>&lt;table&gt;.read</c>.
/// </summary>
public static class TravelPermissions
{
    /// <summary>Make, change, submit and cancel travel requests inside the data scope of the grant.</summary>
    public const string Create = "hrm.travel_requests.create";

    /// <summary>Say how much of the advance is allowed on a request waiting for the caller's approval. Sensitive.</summary>
    public const string Decide = "hrm.travel_requests.decide";

    /// <summary>Record the payout and the return of an advance and close a trip, never for oneself. Sensitive.</summary>
    public const string Settle = "hrm.travel_requests.settle";

    public const string Read = "hrm.travel_requests.read";

    public static IReadOnlyList<string> HandWritten { get; } = [Create, Decide, Settle];
}

/// <summary>Document, number and aggregate types of travel requests (slice S1.75d).</summary>
public static class TravelEvents
{
    public const string AggregateType = "hrm.travel_request";

    public const string DocumentType = "hrm.travel_request";

    public const string NumberType = "hrm.travel_request_no";

    /// <summary>The held-change kind of a write-off of what is left of an advance (part G29, R-3936).</summary>
    public const string WriteOffKind = "hrm.travel_advance.write_off";
}

/// <summary>A trip whose advance is not settled (FR-XM-29): no amount is part of the answer (GHR-06).</summary>
public sealed record OpenTravelAdvance(Guid RequestId, string RequestNo);

/// <summary>The open travel advances of an employment for clearance and final settlement (FR-XM-29, slice S1.75d). In-process; the caller has its own permission check.</summary>
public interface IOpenTravelAdvances
{
    Task<IReadOnlyList<OpenTravelAdvance>> OpenForAsync(Guid employmentId, CancellationToken cancellationToken);
}

/// <summary>Events, owner types and document types of expense claims (slice S1.42).</summary>
public static class ExpenseEvents
{
    /// <summary>Written to the outbox when a claim is approved (FR-HRM-EXP-06): totals by category and coding, for Finance later (D-43).</summary>
    public const string ClaimApproved = "hrm.expense_claim.approved";

    /// <summary>What the company paid to a card issuer for an approved claim (S1.75d, R-2051, R-2059); negative when a match is undone.</summary>
    public const string ClaimCompanyPaid = "hrm.expense_claim.company_paid";

    /// <summary>An approved claim was paid (part G12, B136): {claimId, claim_no, company_id, userId, link}.</summary>
    public const string ClaimReimbursed = "hrm.expense_claim.reimbursed";

    /// <summary>An entry of a travel advance: paid out, applied to a claim or returned (S1.75d, R-2052, R-2059).</summary>
    public const string TravelAdvanceRecorded = "hrm.travel_advance.recorded";

    public const string AggregateType = "hrm.expense_claim";

    public const string DocumentType = "hrm.expense_claim";

    /// <summary>Owner type of the receipt files of a claim (<c>IAttachmentOwner</c>, CR-114).</summary>
    public const string OwnerType = "hrm.expense_claims";

    /// <summary>Source type of the payroll input written for a claim (<c>hrm.pay_inputs.source_type</c>).</summary>
    public const string PayInputSource = "expense_claim";

    /// <summary>Numbering type of claims.</summary>
    public const string NumberType = "hrm.expense_claim_no";
}

/// <summary>The policy flags a line can carry (FR-HRM-EXP-03; the values of <c>hrm.expense_claim_lines.policy_flags</c>).</summary>
public static class ExpenseFlags
{
    public const string OverLimit = "over_limit";

    public const string Duplicate = "duplicate";

    public const string MissingReceipt = "missing_receipt";

    /// <summary>Outside the claim window (<c>hrm.exp.claim_window_days</c>) or dated in the future.</summary>
    public const string OutOfPolicy = "out_of_policy";

    /// <summary>The same receipt file stands in another claim, with another amount or day (part G29, R-3937). A word for the approver; it never stops a claim.</summary>
    public const string ReceiptReused = "receipt_reused";

    /// <summary>One receipt file on several lines of this claim, with different amounts or days (R-3937). Said, never a reason to stop.</summary>
    public const string ReceiptSplit = "receipt_split";

    public static IReadOnlyList<string> All { get; } = [OverLimit, Duplicate, MissingReceipt, OutOfPolicy, ReceiptReused, ReceiptSplit];

    /// <summary>Whether a flag stops a claim whose category refuses flagged lines.</summary>
    public static bool Blocks(string flag) => flag is not (ReceiptReused or ReceiptSplit);
}

/// <summary>The way a claim is paid (<c>hrm.expense_claims.reimburse_via</c>).</summary>
public static class ExpenseReimbursement
{
    public const string Payroll = "payroll";

    public const string PaymentBatch = "payment_batch";
}

/// <summary>A claim that is not finished: still a draft (not submitted) or submitted or approved but not yet paid (FR-XM-29).</summary>
public sealed record OpenExpenseClaim(Guid ClaimId, string ClaimNo, string Status, string PaymentStatus);

/// <summary>
/// The open claims of an employment for clearance and final settlement (FR-XM-29, slice S1.43). In-process; no permission check (the caller has its own);
/// amounts are not part of the answer (GHR-06).
/// </summary>
public interface IExpenseOpenClaims
{
    /// <summary>Claims of the employment that are drafts, or submitted or approved and not paid, oldest first.</summary>
    Task<IReadOnlyList<OpenExpenseClaim>> OpenForAsync(Guid employmentId, CancellationToken cancellationToken);
}

/// <summary>
/// What a payment says about a claim (FR-HRM-EXP-06): paid or failed, with the payment's own reference and, when known, the user whose payment it was. S1.62b (version 2,
/// additive): <paramref name="PaymentLineId"/>, the payment line of an <c>expense_payment</c> run that paid or failed it (kept in <c>payment_line_id</c>).
/// </summary>
public sealed record ExpensePaymentReturn(Guid ClaimId, string Status, string? Reference, DateTimeOffset At, Guid? By = null, Guid? PaymentLineId = null);

/// <summary>
/// The payment's answer to a claim (FR-HRM-EXP-06): the pay run that pays a claim (S1.38) or the payment batch (S1.40a) calls this in the transaction
/// that records the payment. Paid marks the claim <c>reimbursed</c>; failed keeps it approved with payment status <c>failed</c>, so it can be paid
/// again. A claim that was not approved or whose payment already ended is refused (<c>false</c>); the same answer twice changes nothing.
/// </summary>
public interface IExpensePaymentReturn
{
    Task<bool> RecordAsync(ExpensePaymentReturn answer, DbTransaction? transaction, CancellationToken cancellationToken);
}
