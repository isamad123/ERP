using System.Data.Common;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// One fact of an accounting event (slice S1.45, FR-HRM-PAY-30, FR-XM-27): what happened, never an account. <see cref="Kind"/> is the mapping source kind
/// (<c>pay_component</c>, <c>loan</c>, <c>expense</c>, <c>liability</c>, <c>payment</c>), <see cref="Key"/> the code inside it, <see cref="Allocation"/> the cost centre or
/// department code, <see cref="Amount"/> signed (a negative amount is the opposite side: a reversal or a recovery). No employee is ever named (FR-XM-27).
/// </summary>
public sealed record JournalFact(string Kind, string Key, string? Allocation, string? Project, decimal Amount, string? Memo);

/// <summary>An accounting event a module raises through the kernel posting stub (D-43): one per finalized payroll run, loan disbursement, approved claim or liability accrual.</summary>
public sealed record AccountingEventRequest(Guid CompanyId, string SourceModule, string SourceType, Guid SourceId, string Reference, DateOnly EventDate, string CurrencyCode, IReadOnlyList<JournalFact> Facts, Guid ActorId);

/// <summary>What <see cref="IAccountingEvents.RaiseAsync"/> did: the event, its version, and whether it was written (the same source twice changes nothing unless it is a new version).</summary>
public sealed record AccountingEventResult(Guid EventId, int PostingVersion, bool Created);

/// <summary>An accounting event as the journal screens show it.</summary>
public sealed record AccountingEventView(Guid Id, Guid CompanyId, string SourceModule, string SourceType, Guid SourceId, string Reference, int PostingVersion, DateOnly EventDate, string CurrencyCode,
    decimal TotalDebit, decimal TotalCredit, int FactCount, Guid? SupersedesEventId, bool Superseded, Guid? ExportId, DateTimeOffset CreatedAt);

/// <summary>A line of a journal preview or export with the accounts of the customer's mapping.</summary>
public sealed record JournalLineView(int LineNo, string Reference, DateOnly Date, string Account, decimal Debit, decimal Credit, string Currency, string? Allocation, string? Project, string Memo, string? Reverses);

/// <summary>A fact with no mapping (the journal is incomplete).</summary>
public sealed record JournalUnmappedView(string Kind, string Key, string? Allocation);

/// <summary>A journal built from events and the account mappings, before export: <see cref="Exportable"/> when complete and balanced.</summary>
public sealed record JournalPreview(IReadOnlyList<JournalLineView> Lines, IReadOnlyList<JournalUnmappedView> Unmapped, decimal TotalDebit, decimal TotalCredit, bool Balanced, bool Complete, bool Exportable);

/// <summary>An export file of a journal (<c>itg.journal_exports</c>): who made it and when, its checksum and totals. <see cref="Reused"/>: the same events in the same format already had a file, and this is it.</summary>
public sealed record JournalExportView(Guid Id, Guid CompanyId, string Format, DateOnly PeriodFrom, DateOnly PeriodTo, int EventCount, int LineCount, decimal TotalDebit, string CurrencyCode,
    string? Checksum, Guid FileId, string Status, Guid CreatedBy, DateTimeOffset CreatedAt, bool Reused);

/// <summary>A finished journal file.</summary>
public sealed record JournalFileContent(byte[] Content, string ContentType, string FileName, string Checksum);

/// <summary>A refusal of the journal services: a localization key (<c>errors.journal.*</c>) and the HTTP status.</summary>
public sealed class JournalException(string errorKey, int status = 400, object? detail = null) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;

    public int Status { get; } = status;

    public object? Detail { get; } = detail;
}

/// <summary>
/// The kernel posting stub (D-43, slice S1.45): modules raise accounting events here instead of calling a Finance module, which does not exist in Phase 1. An event is
/// append-only and balanced by construction (<c>itg.accounting_events</c>); a correction is a new version that supersedes the old one, a reversal a new version with
/// the facts negated. Never creates ledger tables. Additive contract.
/// </summary>
public interface IAccountingEvents
{
    /// <summary>
    /// Raises the event in the caller's transaction (<paramref name="transaction"/> may be null: the stub then uses its own). The same source raised again with identical facts writes nothing;
    /// with different facts it writes the next version that supersedes the latest one (an empty fact list voids it).
    /// </summary>
    Task<AccountingEventResult> RaiseAsync(AccountingEventRequest request, DbConnection? connection, DbTransaction? transaction, CancellationToken cancellationToken);
}

/// <summary>How far the accounting events of one source are (S1.75b): waiting to be exported, or exported.</summary>
public sealed record JournalSourceState(Guid CompanyId, Guid SourceId, int Waiting, int Exported);

/// <summary>
/// What the accounting events of one source say about one kind of money (S1.83f, R-2387): the sum of the facts of a kind and key in the latest version of the source's event. No account, no cost
/// centre and no person.
/// </summary>
public sealed record JournalFactSum(string SourceType, Guid SourceId, string Reference, string CurrencyCode, string Kind, string Key, decimal Amount);

/// <summary>
/// Journals and their export files (slice S1.45): which events are waiting, a preview with the customer's accounts, the export (a file in the file store with checksum;
/// the same events in the same format give the same file), the history, and the reversal of an exported event. Callers check their own permission first.
/// </summary>
public interface IJournalExports
{
    /// <summary>The events of a company not yet exported (and not replaced by a later version), oldest first; <paramref name="sourceType"/> narrows them.</summary>
    Task<IReadOnlyList<AccountingEventView>> WaitingAsync(Guid companyId, string? sourceType, Guid? sourceId, CancellationToken cancellationToken);

    /// <summary>Every event of one source (all versions), newest first, with the export each went into.</summary>
    Task<IReadOnlyList<AccountingEventView>> EventsOfAsync(Guid companyId, string sourceModule, Guid sourceId, CancellationToken cancellationToken);

    /// <summary>
    /// S1.75b (additive): for each of many sources in the named companies, how many of its events (not replaced by a later version, with at least one fact) wait and how many were exported; a
    /// source without such an event is left out. One read, for an overview; no fact and no amount.
    /// </summary>
    Task<IReadOnlyList<JournalSourceState>> StatesAsync(IReadOnlyCollection<Guid> companyIds, string sourceModule, IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken);

    /// <summary>
    /// S1.83f (additive, R-2387): what the journal says, for a comparison with the books it came from. The events of the named sources, whatever their date, and those of the named source types dated
    /// from <paramref name="firstDay"/> to <paramref name="lastDay"/>, both days included; only the latest version of each, exported or not. An event that was voided has no fact and is left out.
    /// </summary>
    Task<IReadOnlyList<JournalFactSum>> FactSumsAsync(Guid companyId, string sourceModule, IReadOnlyCollection<Guid> sourceIds, IReadOnlyCollection<string> sourceTypes, DateOnly firstDay, DateOnly lastDay,
        CancellationToken cancellationToken);

    Task<JournalPreview> PreviewAsync(Guid companyId, IReadOnlyList<Guid> eventIds, CancellationToken cancellationToken);

    /// <summary>Makes the file (or finds the one the same events already have) and records the events as exported. Refused when the journal is incomplete, unbalanced or has no format.</summary>
    Task<JournalExportView> ExportAsync(Guid companyId, IReadOnlyList<Guid> eventIds, string formatCode, Guid actorId, CancellationToken cancellationToken);

    Task<IReadOnlyList<JournalExportView>> HistoryAsync(Guid companyId, int limit, CancellationToken cancellationToken);

    Task<JournalExportView?> FindAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken);

    Task<JournalFileContent> ReadFileAsync(Guid companyId, Guid exportId, CancellationToken cancellationToken);

    /// <summary>The format codes the customer has switched on (option list <c>itg.journal_formats</c>).</summary>
    Task<IReadOnlyList<string>> FormatsAsync(CancellationToken cancellationToken);

    /// <summary>A reversal event for an exported one (facts negated, next version, supersedes it); it goes out in the next export. Refused for an event not yet exported.</summary>
    Task<AccountingEventResult> ReverseAsync(Guid companyId, Guid eventId, Guid actorId, CancellationToken cancellationToken);
}

/// <summary>Option-list codes and permission-free constants of the journal export (slice S1.45).</summary>
public static class JournalCodes
{
    public const string FormatList = "itg.journal_formats";
    public const string OwnerType = "itg.journal_exports";
    public const string SourceHrm = "hrm";
}
