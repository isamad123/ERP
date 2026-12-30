using System.Text.Json.Nodes;

namespace Erp.Kernel.Contracts.Privacy;

/// <summary>
/// One module's part of a person's data (slice S1.53a, ruling Q1; GHR-05, FR-HRM-PRV-04, PRV-10; CR-108, CR-129 detail a). Every module that keeps
/// data about people registers exactly one source (an architecture test fails a module without one). The HR privacy service asks every source for its part
/// when it exports a person's data, when it works out what an erasure would do and when it applies an approved one; it decides retention and legal holds
/// itself, so a source only reports what it holds and changes what it is told to.
/// </summary>
/// <remarks>
/// A source never reads or changes another module's tables (D-10). It answers for the subject named, never for anybody else: rows about other people are
/// left out, and values that describe another person (a relative's identifier) are withheld. Every change it makes is in the change log.
/// </remarks>
public interface IPersonalDataSource
{
    /// <summary>The module code, for example <c>kernel</c> or <c>hrm</c>.</summary>
    string ModuleCode { get; }

    /// <summary>The data categories the module holds, each with the tables it covers and what an erasure does to it.</summary>
    IReadOnlyList<PersonalDataCategory> Categories { get; }

    /// <summary>A copy of everything the module holds about the subject, grouped by table, for the subject's own export.</summary>
    Task<PersonalDataSection> ExportAsync(PersonalDataSubject subject, CancellationToken cancellationToken);

    /// <summary>How many records of each category the module holds about the subject (categories with none are left out).</summary>
    Task<IReadOnlyList<PersonalDataHolding>> HoldingsAsync(PersonalDataSubject subject, CancellationToken cancellationToken);

    /// <summary>
    /// Applies an approved erasure of the named categories (only categories of this source whose action is erase or anonymise; a kept category is never
    /// passed). Idempotent: a second call changes nothing more. Each change is audited with <see cref="PersonalDataSubject.ActorId"/> and the request's reason.
    /// </summary>
    Task<IReadOnlyList<PersonalDataErased>> EraseAsync(PersonalDataSubject subject, IReadOnlyCollection<string> categories, string reason, CancellationToken cancellationToken);
}

/// <summary>What an erasure does to a category (ruling Q2): erase (records without dependants are deleted), anonymise (an irreversible replacement that keeps statistics) or keep (with the reason).</summary>
public static class PersonalDataActions
{
    public const string Erase = "erase";
    public const string Anonymise = "anonymise";
    public const string Keep = "keep";
}

/// <summary>
/// One data category of a module. <paramref name="RetentionOf"/> names the category whose retention period applies (usually its own code; the kernel's
/// account and audit values follow <c>identity</c>). <paramref name="KeepReason"/> is the localization key of why a kept category is never erased.
/// <paramref name="AttributesIdentity"/>: the category's records must stay attributable to the person while its retention runs, so the identity is
/// anonymised only after it ended (payroll, attendance and similar statutory records).
/// <paramref name="Confidential"/> (S1.93, R-2844): whether the person has such records at all is not told to whoever handles a privacy request: the category is always listed as kept, without a number, and
/// when it is what holds the identity back the reason is a neutral one.
/// </summary>
public sealed record PersonalDataCategory(string Code, string Action, IReadOnlyList<string> Tables, string RetentionOf, string? KeepReason = null, bool AttributesIdentity = false, bool Confidential = false);

/// <summary>
/// The person a request is about: the HR person, every employment of theirs and every user linked to them, and who acts. <paramref name="MergedPersonIds"/> are the
/// retired duplicate records merged into the person (FR-HRM-EMP-18), which hold data of the same human and are exported and erased with them (review S1.53a finding 5).
/// </summary>
public sealed record PersonalDataSubject(Guid PersonId, IReadOnlyList<Guid> EmploymentIds, IReadOnlyList<Guid> UserIds, Guid ActorId, IReadOnlyList<Guid>? MergedPersonIds = null)
{
    /// <summary>The person and every record merged into it.</summary>
    public IReadOnlyList<Guid> PersonIds => [PersonId, .. MergedPersonIds ?? []];
}

/// <summary>A module's part of an export.</summary>
public sealed record PersonalDataSection(string Module, IReadOnlyList<PersonalDataTable> Tables);

/// <summary>The subject's rows of one table, each a JSON object of column to value; <paramref name="Withheld"/> names columns left out and why (localization keys); <paramref name="Truncated"/> when the row limit was reached.</summary>
public sealed record PersonalDataTable(string Table, string Category, IReadOnlyList<JsonObject> Rows, IReadOnlyDictionary<string, string> Withheld, bool Truncated);

/// <summary>
/// How many records of a category a module holds about the subject; <paramref name="Blocked"/> is the localization key of a reason of the module's own why the
/// category cannot be erased now (a linked user who can still sign in), or null.
/// </summary>
public sealed record PersonalDataHolding(string Category, int Records, string? Blocked = null);

/// <summary>What an erasure changed in a category: records deleted and records anonymised.</summary>
public sealed record PersonalDataErased(string Category, int Deleted, int Anonymised);

/// <summary>Why a value is left out of an export (localization keys under <c>privacy.withheld.*</c>).</summary>
public static class PersonalDataWithheld
{
    /// <summary>A secret (a password, token or key) is never exported.</summary>
    public const string Secret = "privacy.withheld.secret";

    /// <summary>A lookup code of an encrypted value carries no information of its own.</summary>
    public const string LookupCode = "privacy.withheld.lookup_code";

    /// <summary>A value about another person (a relative's identifier, the identity of an anonymous rater).</summary>
    public const string OtherPerson = "privacy.withheld.other_person";

    /// <summary>A restricted value (cases, investigations, rehire notes) is disclosed by HR outside the tool.</summary>
    public const string Restricted = "privacy.withheld.restricted";

    /// <summary>Answers others gave about the person (reviews, forms): shown through the review results under their own anonymity and sign-off rules, not in the copy.</summary>
    public const string OthersAnswers = "privacy.withheld.others_answers";
}

/// <summary>
/// Files of a person's records for the privacy tools (slice S1.53a, CR-129 detail a): which are under legal hold and destroying them. Implemented by the
/// kernel's file store; a module names the records it owns (any owner type) and the file ids its rows point at. No access check: the caller has its own.
/// </summary>
public interface IPersonalFiles
{
    /// <summary>
    /// The files of the named owners plus the named files whose content still exists: current, archived, and also those a person removed (status deleted), which keep their content until it is
    /// destroyed; so an erasure takes every file of the person. Not those already destroyed.
    /// </summary>
    Task<IReadOnlyList<PersonalFile>> ListAsync(IReadOnlyCollection<Guid> ownerIds, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>
    /// Destroys the content of each named file (every version of it) that is not under legal hold: the row stays, marked deleted, and the change log records it
    /// with the reason; the content is removed from the store after the row is committed. Answers the files destroyed; held files are left as they are.
    /// </summary>
    Task<IReadOnlyList<Guid>> DestroyAsync(IReadOnlyCollection<Guid> fileIds, string reason, Guid actorId, CancellationToken cancellationToken);
}

/// <summary>One file as <see cref="IPersonalFiles"/> lists it.</summary>
public sealed record PersonalFile(Guid Id, string OwnerType, Guid OwnerId, string FileName, string? DocumentType, long SizeBytes, bool LegalHold, DateTimeOffset UploadedAt);

/// <summary>
/// Destroys the audit key of a data subject that is not a person of HR (additive kernel contract, slice S1.66c, R-1177): a candidate's own id is the subject of the change-log rows
/// that hold their personal values, so once retention or an erasure has anonymised the candidate, that key is destroyed, the values in the log read as erased and the chain still
/// verifies. Recorded as a critical security event. True when a key was destroyed now, false when it already was.
/// </summary>
public interface ISubjectAuditKeys
{
    Task<bool> DestroyAsync(Guid subjectId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// The subjects among <paramref name="subjectIds"/> whose key has not been destroyed (it exists and is live). A module that anonymised a subject and could not destroy the key at the time
    /// asks this to find them again (slice S1.66d, review S1.66c L10); a subject with no key at all is not listed, there is nothing to read.
    /// </summary>
    Task<IReadOnlyList<Guid>> LiveAsync(IReadOnlyCollection<Guid> subjectIds, CancellationToken cancellationToken);
}

/// <summary>
/// Takes a person's e-mail address out of the outbound queue (slice S1.66c, review M1, R-702): the recipient of every queued, sent or failed message to one of the addresses is replaced and
/// any sealed link or code is dropped, so the notification log no longer shows the address after an erasure. The messages themselves (event, time, status) stay. Returns how many were changed.
/// With <c>eventPrefix</c> only the messages of events that start with it are touched (S1.66d review H2: an internal candidate's address is also the employee's own HR mailbox).
/// </summary>
public interface IOutboundErasure
{
    Task<int> EraseRecipientsAsync(IReadOnlyCollection<string> addresses, string replacement, CancellationToken cancellationToken, string? eventPrefix = null);
}

/// <summary>
/// Takes a person's own values out of what the kernel keeps beside a module's records (additive, X3, R-3346): the values an approval request repeats (the fields of its document type with the class
/// personal or restricted, in the request and in its history), and the content of changes held for a second person. The requests themselves stay: who asked, who decided, when and how. It runs in the
/// caller's transaction, so the record and its copies are erased together or not at all; a held change that still waits ends, because nothing is left to apply. Returns how many rows changed; a second
/// call changes nothing.
/// </summary>
public interface IRequestErasure
{
    /// <summary><c>documentIds</c> are the documents whose approval requests lose the person's values, <c>heldSubjectIds</c> the records whose held changes lose their content.</summary>
    Task<int> EraseAsync(IReadOnlyCollection<Guid> documentIds, IReadOnlyCollection<Guid> heldSubjectIds, Guid actorId, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>One message the system sent to an address, as a person may be told of it: the event, the way it went, how it ended and when (never its content, link or code).</summary>
public sealed record OutboundMessageSummary(string? EventCode, string Channel, string Status, DateTimeOffset At);

/// <summary>
/// The messages the system sent to a person's e-mail address, for a data subject's own copy (slice S1.66d, review S1.66c M1, R-1323): the newest first, at most <c>limit</c>. The address is
/// matched without regard to case. A message that was erased (<see cref="IOutboundErasure"/>) no longer matches.
/// </summary>
public interface IOutboundMessageLog
{
    Task<IReadOnlyList<OutboundMessageSummary>> ForRecipientsAsync(IReadOnlyCollection<string> addresses, int limit, CancellationToken cancellationToken, string? eventPrefix = null);
}
