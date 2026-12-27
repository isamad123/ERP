using System.Text.Json;
using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// Permission of the file exchange administration (slice S1.74d, FR-KRN-INT-06). It lets a person set exchanges up; what an exchange imports or exports is decided by its owner's own rights at every run.
/// </summary>
public static class FileExchangePermissions
{
    public const string Manage = "itg.file_exchanges.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } = [new(Manage, "itg", "permissions.itg.file_exchanges.manage", true)];
}

public static class FileExchangeCodes
{
    public const string Import = "import";
    public const string Rates = "exchange_rates";
    public const string Export = "export";

    /// <summary>Starts the exchanges that are due and moves their files on; every five minutes.</summary>
    public const string Job = "kernel.file_exchange";

    /// <summary>One step of one exchange, as its owner.</summary>
    public const string RunJob = "kernel.file_exchange_run";

    public const string Table = "itg.file_exchanges";
    public const string RunsTable = "itg.file_exchange_runs";
    public const string AttentionEvent = "kernel.file_exchange.attention";
    public const string AttentionNotice = "itg.file_exchange_attention";
    public const string NotImportedEvent = "kernel.file_exchange.not_imported";
    public const string NotImportedNotice = "itg.file_exchange_not_imported";

    /// <summary>Failed runs in a row after which an exchange is paused until a person resumes it.</summary>
    public const int PauseAfterFailedRuns = 3;
}

/// <summary>
/// An exchange as a person sets it up. Inbound: <see cref="TemplateId"/>, <see cref="FilePattern"/> and <see cref="AutoCommit"/>. Outbound: <see cref="FileName"/>, <see cref="Source"/>, <see cref="Format"/>
/// and the list's own query as the export centre takes it. <see cref="Content"/> is <c>import</c> (the default of an inbound exchange), <c>exchange_rates</c> (a rate source, FR-ADM-LOC-03: no template, and
/// <see cref="AutoCommit"/> must be said, because a rates file is written whole or not at all) or <c>export</c>. <see cref="ConnectorId"/> names the SFTP server and is left out for a shared folder.
/// </summary>
public sealed record FileExchangeRequest(string Name, Guid? CompanyId, string Direction, string Transport, Guid? ConnectorId, string? Folder,
    string? FilePattern, Guid? TemplateId, bool? AutoCommit,
    string? FileName, string? Source, string? Format, JsonElement? Query, string? Search, string? Sort, IReadOnlyList<string>? Columns, string? Language,
    string Frequency, string RunTime, string? TimeZone, int? Weekday, int? MonthDay, long? RowVersion, string? Content = null);

public sealed record FileExchangeView(Guid Id, string Name, Guid CompanyId, string Direction, string Transport, Guid? ConnectorId, string Folder, Guid OwnerId, string? OwnerName,
    string? FilePattern, Guid? TemplateId, bool AutoCommit, string? FileName, string? Source, string? Format, JsonElement? Definition,
    string Frequency, string RunTime, string TimeZone, int? Weekday, int? MonthDay, string Status, string? PausedReason, int ConsecutiveFailures, DateTimeOffset NextRunAt, DateTimeOffset? LastRunAt, long RowVersion, string Content)
{
    /// <summary>An outgoing list without a company filter: its file holds the rows of every company the owner may see, whatever company the exchange is filed under (S1.74d4, R-2572, additive).</summary>
    public bool AllCompanies { get; init; }

    /// <summary>Why the last run failed, while the runs since the last good one have failed (R-2576, additive): an exchange that a new rule stops says so before it is paused.</summary>
    public string? LastErrorKey { get; init; }

    /// <summary>The name of the import template, by language (S1.74d4, additive).</summary>
    public IReadOnlyDictionary<string, string>? TemplateName { get; init; }
}

/// <summary>
/// One file of an exchange, or a run that failed before a file. <see cref="Status"/>: <c>checking</c> and <c>committing</c> (the import centre works on it), <c>attention</c> (it waits there for a person),
/// <c>exporting</c>, <c>done</c>, <c>duplicate</c> (the same content was taken before) or <c>failed</c>. <see cref="ArchiveFileId"/> is the kept copy's file while there is one: a legal hold is set by it
/// (<c>PUT /api/doc/attachments/{id}/legal-hold</c>); the copy itself is still its owner's only.
/// </summary>
public sealed record FileExchangeRunView(Guid Id, Guid ExchangeId, DateTimeOffset DueAt, string Status, string? FileName, long? SizeBytes, string? Sha256, bool Archived, Guid? ImportBatchId, Guid? ExportId,
    int Attempts, string? ErrorKey, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, Guid? ArchiveFileId);

public sealed record FileExchangeFile(byte[] Content, string FileName);

public interface IFileExchangeService
{
    Task<IReadOnlyList<FileExchangeView>> ListAsync(CancellationToken cancellationToken);

    Task<FileExchangeView> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Saves a new exchange; the caller becomes its owner, the person every run acts as.</summary>
    Task<FileExchangeView> CreateAsync(FileExchangeRequest request, CancellationToken cancellationToken);

    /// <summary>Changes an exchange; the caller becomes its owner.</summary>
    Task<FileExchangeView> ChangeAsync(Guid id, FileExchangeRequest request, CancellationToken cancellationToken);

    Task<FileExchangeView> PauseAsync(Guid id, CancellationToken cancellationToken);

    Task<FileExchangeView> ResumeAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Makes an active exchange due now; the worker takes it within five minutes.</summary>
    Task<FileExchangeView> RunNowAsync(Guid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<FileExchangeRunView>> RunsAsync(Guid id, int limit, CancellationToken cancellationToken);

    /// <summary>The archived copy of a run's file; only the person the run acted as may read it, and each read is logged.</summary>
    Task<FileExchangeFile> ArchivedFileAsync(Guid id, Guid runId, CancellationToken cancellationToken);
}

public sealed class FileExchangeException(int status, string errorKey) : Exception(errorKey)
{
    public const string NotFound = "errors.file_exchange.not_found";
    public const string Invalid = "errors.file_exchange.invalid";
    public const string NameTaken = "errors.file_exchange.name_taken";
    public const string FolderInvalid = "errors.file_exchange.folder_invalid";
    public const string PatternInvalid = "errors.file_exchange.pattern_invalid";
    public const string TimeInvalid = "errors.file_exchange.time_invalid";
    public const string ConnectorInvalid = "errors.file_exchange.connector_invalid";
    public const string TemplateInvalid = "errors.file_exchange.template_invalid";
    public const string RatesNeedCommit = "errors.file_exchange.rates_need_commit";
    public const string RatesForbidden = "errors.file_exchange.rates_forbidden";
    public const string NeedsApproval = "errors.file_exchange.needs_approval";
    public const string NeedsReason = "errors.file_exchange.needs_reason";

    /// <summary>The company filter names a list that has none, or another company than the exchange's (R-2570).</summary>
    public const string CompanyFilter = "errors.file_exchange.company_filter";

    /// <summary>The list, or a column of it, never leaves by itself (R-2573).</summary>
    public const string KeptIn = "errors.file_exchange.kept_in";
    public const string NotPaused = "errors.file_exchange.not_paused";
    public const string NotActive = "errors.file_exchange.not_active";
    public const string NotYours = "errors.file_exchange.not_yours";
    public const string NoArchive = "errors.file_exchange.no_archive";
    public const string OwnerInactive = "errors.file_exchange.owner_inactive";
    public const string OwnerForbidden = "errors.file_exchange.owner_forbidden";
    public const string OwnerChanged = "errors.file_exchange.owner_changed";
    public const string TimedOut = "errors.file_exchange.timed_out";
    public const string TooManyFailures = "errors.file_exchange.too_many_failures";
    public const string PausedByPerson = "errors.file_exchange.paused_by_person";
    public const string TakenBefore = "errors.file_exchange.taken_before";
    public const string ImportFailed = "errors.file_exchange.import_failed";
    public const string ExportFailed = "errors.file_exchange.export_failed";

    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}
