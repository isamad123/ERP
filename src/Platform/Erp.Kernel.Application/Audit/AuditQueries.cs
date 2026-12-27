using System.Text.Json.Nodes;

namespace Erp.Kernel.Application.Audit;

/// <summary>Filters of the change-log search (FR-KRN-AUD-04): user, entity, record, date range, action, source.</summary>
public sealed record ChangeQuery(Guid? UserId, string? EntityType, Guid? EntityId, DateTimeOffset? From, DateTimeOffset? To, string? Action, string? Source, string? Cursor, int Limit);

/// <summary>
/// One change-log entry as an allowed viewer sees it: protected values decrypted, or hidden by field security.
/// <see cref="ActorName"/> (slice S1.12c, record-history panel): the display name of the person who made the change, null
/// for system and job changes or a person who no longer exists.
/// </summary>
public sealed record ChangeItem(
    Guid Id,
    DateTimeOffset OccurredAt,
    Guid? ActorUserId,
    string ActorKind,
    string EntityType,
    Guid EntityId,
    Guid? CompanyId,
    string Action,
    string? Source,
    Guid? CorrelationId,
    string? IpAddress,
    JsonArray Changes,
    string? ActorName = null);

/// <summary>A page of results, newest first; <see cref="Next"/> is the cursor of the following page.</summary>
public sealed record AuditPage<T>(IReadOnlyList<T> Items, string? Next);

public sealed record AccessLogQuery(Guid? UserId, string? EntityType, Guid? EntityId, DateTimeOffset? From, DateTimeOffset? To, string? Cursor, int Limit);

/// <summary>
/// One look at sensitive fields. Who looked (slice S1.98, R-2961, R-3020): <see cref="ActorKind"/> is a word of <see cref="LookActors"/> and <see cref="ActorName"/> the name of the user, of the
/// vendor's support person (the look was made under a support grant, whose number is then the actor) or of the connected system; null for the system itself and for an actor nobody knows any more.
/// </summary>
public sealed record AccessLogItem(Guid Id, DateTimeOffset OccurredAt, Guid ActorUserId, string EntityType, Guid? EntityId, IReadOnlyList<string> Fields, string Action, int? RowCount, Guid? CorrelationId,
    string? ActorName = null, string ActorKind = LookActors.Unknown);

/// <summary>What kind of actor looked (review S1.98 M1): a look from outside the company must never read like one of the system.</summary>
public static class LookActors
{
    public const string User = "user";
    public const string SystemItself = "system";
    public const string Support = "support";
    public const string ApiClient = "api_client";
    public const string Unknown = "unknown";
}

public sealed record SecurityEventQuery(string? EventType, string? Severity, string? Actor, string? Subject, DateTimeOffset? From, DateTimeOffset? To, string? Cursor, int Limit);

public sealed record SecurityEventItem(Guid Id, DateTimeOffset OccurredAt, string EventType, string? Actor, string? Subject, string Severity, JsonObject Details);

/// <summary>The CSV of an export and the number of rows in it (at most <see cref="AuditLimits.ExportRows"/>).</summary>
public sealed record AuditExport(string Csv, int Rows, bool Truncated);

/// <summary>
/// Result of a chain check (FR-KRN-AUD-03): <see cref="Intact"/> or the first broken row and what is wrong with it.
/// <see cref="Findings"/> lists every problem found (row changed, link broken, anchor mismatch, control-plane copy mismatch).
/// </summary>
public sealed record ChainVerification(
    DateOnly From,
    DateOnly To,
    bool Intact,
    long RowsChecked,
    int DaysChecked,
    Guid? BrokenRowId,
    DateTimeOffset? BrokenAt,
    string? Problem,
    bool ControlPlaneCompared,
    IReadOnlyList<string> Findings);

public static class AuditLimits
{
    /// <summary>Export cap per request in Release 1.0 (ruling Q10); larger exports become background jobs (S1.16).</summary>
    public const int ExportRows = 10_000;

    public const int DefaultPage = 50;

    public const int MaxPage = 200;

    /// <summary>Longest range one verification request may check (a year); longer checks run day by day as jobs (S1.11).</summary>
    public const int MaxVerifyDays = 366;
}

/// <summary>
/// Reading the audit log (FR-KRN-AUD-04, FR-KRN-AUD-07, ADM-USR-04). Values pass through the field security of the record's
/// table for the viewer; viewing decrypted personal values and exporting are written to the access log (ruling Q6).
/// </summary>
public interface IAuditQueryService
{
    Task<AuditPage<ChangeItem>> ChangesAsync(ChangeQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// One record's history, or null when the viewer may not read that record (no read permission, outside the data scope,
    /// or a table without its own read API and no <c>aud.changes.view</c>).
    /// </summary>
    Task<IReadOnlyList<ChangeItem>?> HistoryAsync(string entityType, Guid entityId, CancellationToken cancellationToken);

    Task<AuditPage<AccessLogItem>> AccessLogAsync(AccessLogQuery query, CancellationToken cancellationToken);

    Task<AuditPage<SecurityEventItem>> SecurityEventsAsync(SecurityEventQuery query, CancellationToken cancellationToken);

    /// <summary>The signed-in user's own sign-in history (ruling Q10: everyone may see theirs).</summary>
    Task<AuditPage<SecurityEventItem>> MySignInsAsync(string? cursor, int limit, CancellationToken cancellationToken);

    Task<AuditExport> ExportChangesAsync(ChangeQuery query, CancellationToken cancellationToken);
}

/// <summary>Recomputes the hash chain for a date range and names the first broken row (FR-KRN-AUD-03).</summary>
public interface IAuditVerifier
{
    Task<ChainVerification> VerifyAsync(DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken);
}

/// <summary>One archived month as the archive list shows it (FR-KRN-AUD-05; slice S1.74a).</summary>
public sealed record AuditArchiveView(Guid Id, string Table, DateOnly Month, long Rows, DateTimeOffset ArchivedAt, DateTimeOffset? VerifiedAt, System.Text.Json.JsonElement? Verification, DateTimeOffset? DroppedAt);

/// <summary>The result of verifying one archive file: <see cref="Problems"/> are codes, never values (FR-KRN-AUD-05).</summary>
public sealed record AuditArchiveCheck(Guid Id, bool Ok, long RowsChecked, IReadOnlyList<string> Problems);

/// <summary>A refusal of the archive service with its message key and HTTP status.</summary>
public sealed class AuditArchiveException(string key, int status) : Exception(key)
{
    public int Status { get; } = status;
}

/// <summary>The archived months of the audit log and a repeatable verification of one archive file (FR-KRN-AUD-05; slice S1.74a, R-1268).</summary>
public interface IAuditArchives
{
    Task<IReadOnlyList<AuditArchiveView>> ListAsync(CancellationToken cancellationToken);

    Task<AuditArchiveCheck> VerifyAsync(Guid id, CancellationToken cancellationToken);
}
