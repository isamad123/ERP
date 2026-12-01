using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// Make the payment batches of a finalized run: one per payment mode, and for bank transfers and mobile wallets one per company bank account named here. A mode with no lines
/// makes no batch. <see cref="TemplateId"/> names the bank file template of a batch (else the company bank account's <c>salary_file_format</c> code is looked up); cheque and cash have no file.
/// </summary>
public sealed record PaymentBatchesRequest(Guid? CompanyBankAccountId, Guid? WalletBankAccountId, Guid? TemplateId, Guid? WalletTemplateId, DateOnly? ValueDate);

/// <summary>Cancel a batch before anything in it is paid, with a reason.</summary>
public sealed record PaymentBatchCancelRequest(string? Reason);

/// <summary>Mark a cheque or cash line issued or paid by hand (Q4); <see cref="Status"/> is <c>issued</c> or <c>paid</c>.</summary>
public sealed record PaymentLineMarkRequest(string Status, string? Reference, DateOnly? ValueDate);

/// <summary>Load a bank's reply: the file text and how to read it (else the neutral example layout) and the file name for the record.</summary>
public sealed record PaymentReplyRequest(string Content, ReplyMapping? Mapping, string? FileName);

/// <summary>Pay failed lines again: the lines (all failed lines of the batch when empty), an optional value date for the new batch.</summary>
public sealed record PaymentReissueRequest(IReadOnlyList<Guid>? LineIds, Guid? TemplateId, Guid? CompanyBankAccountId, DateOnly? ValueDate);

public interface IPaymentBatchService
{
    Task<PeopleResult> CreateAsync(Guid runId, PaymentBatchesRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> CoverageAsync(Guid runId, CancellationToken cancellationToken);

    Task<PeopleResult> ListAsync(Guid? runId, string? status, int limit, int offset, CancellationToken cancellationToken);

    Task<PeopleResult> DetailAsync(Guid batchId, int limit, int offset, CancellationToken cancellationToken);

    Task<PeopleResult> ValidateAsync(Guid batchId, CancellationToken cancellationToken);

    Task<PeopleResult> DownloadAsync(Guid batchId, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid batchId, PaymentBatchCancelRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> RevealAsync(Guid lineId, CancellationToken cancellationToken);
}

public interface IPaymentStatusService
{
    Task<PeopleResult> ImportReplyAsync(Guid batchId, PaymentReplyRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> MarkAsync(Guid lineId, PaymentLineMarkRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> FailedQueueAsync(Guid? runId, int limit, int offset, CancellationToken cancellationToken);

    Task<PeopleResult> ReissueAsync(Guid batchId, PaymentReissueRequest request, CancellationToken cancellationToken);
}
