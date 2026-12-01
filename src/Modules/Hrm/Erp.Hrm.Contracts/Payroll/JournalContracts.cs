namespace Erp.Hrm.Contracts.Payroll;

/// <summary>Permissions of the payroll journal export (slice S1.45, CR-101 detail; hand-written, in <c>permissions.json</c>).</summary>
public static class JournalPermissions
{
    /// <summary>See the accounting events waiting for export, the preview with the customer's accounts and the export history.</summary>
    public const string Read = "hrm.pay.journal.read";

    /// <summary>Make or fetch a journal export file; exporting a run's journal also marks the run posted (<c>IPayRunStages.MarkPostedAsync</c>).</summary>
    public const string Export = "hrm.pay.journal.export";

    /// <summary>Reverse an exported accounting event: the next export carries the negated lines (FR-XM-27, FR-XM-06).</summary>
    public const string Reverse = "hrm.pay.journal.reverse";

    /// <summary>The codes declared in <c>permissions.json</c>.</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read, Export, Reverse];
}

/// <summary>Names of the journal export's consumer and its errors (slice S1.45).</summary>
public static class JournalCodesHrm
{
    /// <summary>The event consumer that turns finalized runs, loan payouts, repayments and approved claims into accounting events (idempotent per event).</summary>
    public const string Consumer = "hrm.journal_events";

    public const string SourceModule = "hrm";

    public const string RunNotFinalized = "errors.hrm.journal.run_not_finalized";
    public const string RunNoEvent = "errors.hrm.journal.run_no_event";
    public const string FormatRequired = "errors.hrm.journal.format_required";
    public const string CompanyRequired = "errors.hrm.journal.company_required";
}
