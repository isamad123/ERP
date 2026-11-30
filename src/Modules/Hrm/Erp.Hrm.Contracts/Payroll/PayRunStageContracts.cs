using System.Data.Common;

namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// What a stage move of a run asked through <see cref="IPayRunStages"/> did: <see cref="Changed"/> is false when the run already was there (the same call twice
/// changes nothing); <see cref="ErrorKey"/> is the refusal (a localization key) when the run cannot make the move; <see cref="Status"/> is the run's status after.
/// </summary>
public sealed record PayRunStageAnswer(bool Changed, string? ErrorKey, string? Status)
{
    public bool Refused => ErrorKey is not null;
}

/// <summary>
/// The stages of a finalized run that other parts of payroll report (slice S1.38b Build item 8, ruling Q5): S1.40 calls <see cref="MarkPaidAsync"/> when every
/// payment line of the run is paid or written off, S1.45 calls <see cref="MarkPostedAsync"/> after the journal export. A run moves forward only (locked, paid,
/// posted, closed): a run posted before it is paid stays posted and records that it was paid. Paid also tells the expense claims the run paid that they are paid
/// (<c>IExpensePaymentReturn</c>, S1.42). <c>by</c> is the user the move is recorded for (the person who confirmed the payment or ran the export; a job passes the
/// user it runs for). Each call runs in the caller's transaction when one is given, else in its own; the same call twice changes nothing.
/// </summary>
public interface IPayRunStages
{
    /// <summary>The run's money is paid (status <c>locked</c> to <c>paid</c>; a posted run records it). Refused for a run that is not finalized.</summary>
    Task<PayRunStageAnswer> MarkPaidAsync(Guid payRunId, Guid by, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>The run's journal was exported (status <c>locked</c> or <c>paid</c> to <c>posted</c>, with the export's id in the stage log). Refused for a run that is not finalized.</summary>
    Task<PayRunStageAnswer> MarkPostedAsync(Guid payRunId, Guid exportId, Guid by, DbTransaction? transaction, CancellationToken cancellationToken);
}
