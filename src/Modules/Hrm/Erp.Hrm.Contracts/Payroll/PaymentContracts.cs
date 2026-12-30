namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions of payment batches and bank files (slice S1.40a, CR-094 S1.40a detail; FR-HRM-PAY-23 to -25). The reads (<c>hrm.payment_batches.read</c>, <c>hrm.payment_lines.read</c>)
/// are generated; the writes of both tables are closed, so their codes are declared here (permissions.json). Every one is sensitive: it moves money or shows where it goes.
/// </summary>
public static class PaymentPermissions
{
    public const string BatchesRead = "hrm.payment_batches.read";
    public const string LinesRead = "hrm.payment_lines.read";

    /// <summary>Make the payment batches of a finalized run, validate them, cancel one before payment (the code the generated create had).</summary>
    public const string BatchesCreate = "hrm.payment_batches.create";

    /// <summary>Download the bank file of a validated batch (CR-094): who and when is recorded; the file carries account numbers, so it is also in the access log.</summary>
    public const string BankFileDownload = "hrm.pay.bankfile.download";

    /// <summary>Load the bank's reply file, mark cheque and cash lines issued or paid by hand, and confirm the payments of a bank batch without a file of the bank, which the maker of the batch does only when nobody else can (FR-HRM-PAY-25; G23, R-3636).</summary>
    public const string StatusImport = "hrm.pay.payment_status.import";

    /// <summary>Pay a failed line again as a new line in a new batch (FR-HRM-PAY-25, FR-XM-06).</summary>
    public const string Reissue = "hrm.payment_lines.reissue";

    /// <summary>Show a line's account number and IBAN in full (access-logged; field security still applies, GHR-02).</summary>
    public const string Reveal = "hrm.payment_lines.reveal";

    /// <summary>Every code declared in permissions.json for the payment services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [BatchesCreate, BankFileDownload, StatusImport, Reissue, Reveal];
}

/// <summary>Event types the payment services write to the outbox (no personal data; ids and totals only).</summary>
public static class PaymentEvents
{
    public const string BatchCreated = "hrm.payment_batch.created";
    public const string BatchDownloaded = "hrm.payment_batch.downloaded";
    public const string LineFailed = "hrm.payment_line.failed";
    public const string ReplyImported = "hrm.payment_batch.reply_imported";
    /// <summary>Payments of a batch were confirmed as made without a file of the bank (G23, R-3635): ids, number of lines, who, and whether it was done alone.</summary>
    public const string BatchConfirmed = "hrm.payment_batch.confirmed";
    public const string RunPaid = "hrm.pay_run.paid";

    /// <summary>The owner type of a batch's bank file in the file store.</summary>
    public const string OwnerType = "hrm.payment_batches";
}
