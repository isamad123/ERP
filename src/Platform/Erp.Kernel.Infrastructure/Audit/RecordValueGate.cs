namespace Erp.Kernel.Infrastructure.Audit;

/// <summary>
/// Records whose own rules narrow who sees their values, beyond the table's permission (a custom object's role list, ruling R-1718). The change log keeps
/// every entry; a reader the record refuses gets no history of it and finds only hidden values in a search.
/// </summary>
public interface IRecordValueGate
{
    /// <summary>The full entity type as the logs name it.</summary>
    string EntityType { get; }

    /// <summary>Those of <paramref name="ids"/> whose values the caller may not see.</summary>
    Task<IReadOnlySet<Guid>> RefusedAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}
