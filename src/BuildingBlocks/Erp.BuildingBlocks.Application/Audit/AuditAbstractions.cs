namespace Erp.BuildingBlocks.Application.Audit;

/// <summary>
/// How the change log records one table (slice S1.07, generated from the data design into each module's audit catalogue).
/// <see cref="KeyColumn"/> identifies a row (<c>entity_id</c>); <see cref="CompanyColumn"/>, <see cref="PersonColumn"/> and
/// <see cref="EmploymentColumn"/> locate its company and data subject; <see cref="FieldClasses"/> maps column to
/// <c>salary</c>, <c>personal</c> or <c>restricted</c>. <see cref="NeverDeleted"/> marks a table whose rows the database never lets anyone delete (design key
/// <c>never_deleted</c>, slice S1.40a): the audit coverage test then asserts the create and update entries and that the delete is refused.
/// <see cref="Withheld"/> names the columns only a view of their own may show (design key <c>api_withheld</c>, R-2625): the log keeps them, its pages and exports never show the value.
/// </summary>
public sealed record AuditedTable(
    Type EntityType,
    string Table,
    bool Audited,
    string? Reason,
    string? KeyColumn,
    string? CompanyColumn,
    string? PersonColumn,
    string? EmploymentColumn,
    IReadOnlyDictionary<string, string>? FieldClasses,
    bool NeverDeleted = false,
    IReadOnlyList<string>? Withheld = null)
{
    public string? ClassOf(string column) => FieldClasses is { } classes && classes.TryGetValue(column, out var c) ? c : null;
}

/// <summary>Every table of the modules the host loads, by CLR type (registered by the host from each module's catalogue).</summary>
public sealed class AuditCatalog(IEnumerable<AuditedTable> tables)
{
    private readonly Dictionary<Type, AuditedTable> _byType = tables.ToDictionary(t => t.EntityType);
    private readonly Dictionary<string, AuditedTable> _byName = tables.ToDictionary(t => t.Table, StringComparer.Ordinal);

    public IReadOnlyCollection<AuditedTable> All => _byType.Values;

    public AuditedTable? Find(Type entityType) => _byType.GetValueOrDefault(entityType);

    public AuditedTable? Find(string table) => _byName.GetValueOrDefault(table);
}

/// <summary>Where a change came from (FR-KRN-AUD-01, CR-026): decided by the server, never taken from request input.</summary>
public static class AuditSources
{
    public const string Ui = "ui";
    public const string Api = "api";
    public const string Import = "import";
    public const string Job = "job";
    public const string System = "system";

    /// <summary>A change made through AI and confirmed by the signed-in person, who is the entry's actor (FR-KRN-AUD-06; slice S1.74a, R-1269).</summary>
    public const string Ai = "ai";
}

/// <summary>Who acted (aud.change_log.actor_kind).</summary>
public static class ActorKinds
{
    public const string User = "user";
    public const string ApiClient = "api_client";
    public const string Job = "job";
    public const string System = "system";
}

/// <summary>
/// The request's audit context (slice S1.07): one correlation id per request (returned in the <c>X-Correlation-Id</c>
/// answer header), the client address and the source. Outside a request (migrator, jobs) the values describe the process.
/// </summary>
public interface IAuditContext
{
    Guid CorrelationId { get; }

    string? IpAddress { get; }

    string Source { get; }

    /// <summary>The acting user, or null when no person acts (system).</summary>
    Guid? ActorUserId { get; }

    string ActorKind { get; }
}

/// <summary>
/// What the change log must not record about one row (slice S1.49b, CR-113: the rater of an anonymous review is never derivable). <see cref="HiddenColumns"/> are left out of the entry
/// altogether, and (unless <see cref="KeepActor"/> is set: a rule that only hides free text, S1.66c) the entry names the system as its actor, with no client address and no correlation id, so a reader of the log cannot tell who wrote the row.
/// </summary>
public sealed record AuditAnonymised(IReadOnlySet<string> HiddenColumns, bool KeepActor = false);

/// <summary>
/// A module's rule for rows whose writer must stay unknown (slice S1.49b). The change-log writer asks it, inside the saving transaction and after the row is written, for every audited row of the
/// tables it answers for; it answers null for any other row. Registered per module; absent means no row is anonymised.
/// </summary>
public interface IAuditAnonymity
{
    /// <summary>The tables this rule is asked about (full names such as <c>hrm.form_responses</c>).</summary>
    IReadOnlySet<string> Tables { get; }

    /// <summary>What to leave out for this row, or null when the row is audited as usual. Runs on the saving transaction's connection.</summary>
    Task<AuditAnonymised?> CheckAsync(string table, Guid entityId, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Entity types whose change-log and access-log entries are listed only to holders of <see cref="Permission"/> (slice S1.72a review M8, R-1209; additive): the
/// entries stay in the audit chain, complete, but a reader without the permission (an administrator or auditor who is not designated for these records) finds
/// no entry of them, so the log does not reveal that such a record exists or who worked on it. Registered per module; absent means every type is listed as usual.
/// </summary>
public interface IRestrictedAuditEntities
{
    /// <summary>Full entity types as the logs name them, such as <c>hrm.cases</c>.</summary>
    IReadOnlySet<string> EntityTypes { get; }

    /// <summary>The permission that lists them.</summary>
    string Permission { get; }
}

/// <summary>
/// Matters that concern the reader (slice X2, review point R-3775; additive): their entries stay in the audit chain, complete, and are never listed to that reader, whatever their role. Registered
/// per module beside <see cref="IRestrictedAuditEntities"/>.
/// </summary>
public interface IOwnMatterAuditEntities
{
    /// <summary>The ids of the records (of every type the module keeps for such a matter) the caller finds no entry of.</summary>
    Task<IReadOnlyCollection<Guid>> OwnMattersAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Records whose own rules narrow who sees their values, beyond the table's permission (a custom object's role list, ruling R-1718; one's own separation, R-1750). The change log keeps
/// every entry; a reader the record refuses gets no history of it and finds only hidden values in a search.
/// </summary>
public interface IRecordValueGate
{
    /// <summary>The full entity type as the logs name it.</summary>
    string EntityType { get; }

    /// <summary>Those of <paramref name="ids"/> whose values the caller may not see.</summary>
    Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>Those of <paramref name="ids"/> the caller is not told exist (additive; X3, R-3352): a search leaves their entries out instead of showing them with hidden values. None unless the gate says so.</summary>
    Task<IReadOnlySet<Guid>> UntoldAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
}
