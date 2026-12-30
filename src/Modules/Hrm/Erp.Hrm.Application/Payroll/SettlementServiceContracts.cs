using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>Opens the settlement of an accepted separation (ruling Q3: from acceptance, before the last working day).</summary>
public sealed record SettlementOpen(Guid? SeparationId);

/// <summary>The row version a settlement action was read against.</summary>
public sealed record SettlementAction(long? RowVersion);

/// <summary>A line HR adds by hand (ruling Q4 for assets): a manual kind, the component (null: the one the policy names for the kind), a positive amount and the note why.</summary>
public sealed record SettlementLineInput(string? Kind, Guid? ComponentId, decimal? Amount, string? Note, long? RowVersion)
{
    public const int MaxNote = 500;
}

/// <summary>An unreturned asset HR records as an open item (ruling Q4: no asset module in 1.0): its description, its value (for a recovery) and the version read.</summary>
public sealed record SettlementAssetInput(string? Title, decimal? Amount, long? RowVersion)
{
    public const int MaxTitle = 200;
}

/// <summary>How one open item is closed (FR-XM-29): <c>recovered</c>, <c>written_off</c> (reason; waits for approval) or <c>reassigned</c> (reason and the person).</summary>
public sealed record SettlementResolve(string? Resolution, string? Reason, Guid? ToUserId, long? RowVersion)
{
    public const int MaxReason = 500;
}

/// <summary>
/// Cancels a settlement (ruling Q6: before its run is locked); the reason is kept. <c>openAttendance</c> (G24, R-3860): the calculated run is cancelled too, so the leaver's attendance opens again; a checker
/// who did not work on the settlement only.
/// </summary>
public sealed record SettlementCancel(string? Reason, long? RowVersion, bool? OpenAttendance = null);

/// <summary>The query of the settlement list.</summary>
public sealed record SettlementQuery(string? Status, Guid? EmploymentId, string? Search, int Page, int PageSize);

/// <summary>
/// The final settlement (slice S1.43; FR-HRM-PAY-26, -27, FR-XM-29, FR-XM-05, FR-XM-32, FR-HRM-ONB-17). Every call checks its permission, the data scope of
/// <c>hrm.final_settlements</c> and the salary class of amounts; nobody acts on their own settlement.
/// </summary>
public interface ISettlementService
{
    Task<PeopleResult> ListAsync(SettlementQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> OpenAsync(SettlementOpen request, CancellationToken cancellationToken);

    Task<PeopleResult> CalculateAsync(Guid id, SettlementAction request, CancellationToken cancellationToken);

    Task<PeopleResult> AddLineAsync(Guid id, SettlementLineInput request, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveLineAsync(Guid id, Guid lineId, SettlementAction request, CancellationToken cancellationToken);

    Task<PeopleResult> AddAssetAsync(Guid id, SettlementAssetInput request, CancellationToken cancellationToken);

    Task<PeopleResult> ResolveAsync(Guid id, Guid itemId, SettlementResolve request, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, SettlementAction request, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, SettlementCancel request, CancellationToken cancellationToken);

    Task<PeopleResult> IssueDocumentsAsync(Guid id, SettlementAction request, CancellationToken cancellationToken);

    /// <summary>The employee's own settlement: status, last working day, net (their own amount) and documents (FR-HRM-ONB-17).</summary>
    Task<PeopleResult> MineAsync(CancellationToken cancellationToken);

    /// <summary>The employee acknowledges their own statement and full-and-final letter (FR-HRM-PAY-27).</summary>
    Task<PeopleResult> AcknowledgeAsync(Guid id, SettlementAction request, CancellationToken cancellationToken);

    /// <summary>The statement or the full-and-final letter of the caller's own settlement as the file that was issued (gap part G24, R-3861: the page of letters is closed to a leaver).</summary>
    Task<PeopleResult> OwnDocumentAsync(Guid id, Guid letterId, CancellationToken cancellationToken);
}
