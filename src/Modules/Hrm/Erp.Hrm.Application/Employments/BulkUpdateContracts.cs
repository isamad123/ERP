using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Employments;

/// <summary>A new bulk update (slice S1.73a instalment 2, FR-HRM-EMP-12, R-955): it is previewed as it is made (one item per person with the old and the new value).</summary>
public sealed class BulkUpdateRequest
{
    public Guid? CompanyId { get; init; }

    /// <summary>The field to change: <c>orgUnitId</c>, <c>branchId</c>, <c>locationId</c>, <c>positionId</c>, <c>gradeId</c>, <c>title</c>, <c>managerEmploymentId</c>, <c>workSchedule</c> or <c>fte</c>.</summary>
    public string? Field { get; init; }

    /// <summary>The new value as text (an id, a title, a schedule, a decimal); empty with <see cref="Clear"/>.</summary>
    public string? Value { get; init; }

    /// <summary>Empty the field (optional fields only).</summary>
    public bool? Clear { get; init; }

    /// <summary>The event kind each change is recorded as: promotion, demotion, transfer or grade_change.</summary>
    public string? Kind { get; init; }

    /// <summary>The reason code of that kind in the employment catalogue.</summary>
    public string? ReasonCode { get; init; }

    public DateOnly? EffectiveDate { get; init; }

    /// <summary>Why, shown to the approver.</summary>
    public string? Reason { get; init; }

    public BulkSelection? Selection { get; init; }
}

/// <summary>Apply the next chunk of an approved bulk update.</summary>
public sealed class BulkApplyRequest
{
    /// <summary>How many people to change in this call (default 100, at most 500); call again until nothing remains.</summary>
    public int? Limit { get; init; }
}

/// <summary>Roll back the next chunk of an applied bulk update by corrective events from the old values.</summary>
public sealed class BulkRollbackRequest
{
    /// <summary>The reason code of the corrective events (a code of the batch's event kind).</summary>
    public string? ReasonCode { get; init; }

    /// <summary>The day the old value is back (default today); not before the batch's effective date.</summary>
    public DateOnly? EffectiveDate { get; init; }

    public int? Limit { get; init; }
}

/// <summary>The bulk update services (slice S1.73a instalment 2, FR-HRM-EMP-12). Reads of the batches and their items stay the generated <c>/api/hrm/bulk-updates</c> and <c>/api/hrm/bulk-update-items</c>.</summary>
public interface IBulkUpdateService
{
    Task<PeopleResult> CreateAsync(BulkUpdateRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> ApplyAsync(Guid id, BulkApplyRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> RollbackAsync(Guid id, BulkRollbackRequest request, CancellationToken cancellationToken);
}
