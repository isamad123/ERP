namespace Erp.Hrm.Application.People;

/// <summary>
/// Whose the records of a list are (part G29, B135, R-3939; FR-HRM-EXP-03, FR-HRM-LON-02): employee number and name for the claims, trips or loans of one page, and the kind of each loan. Only records the caller may
/// read are answered, each name by the caller's own field rules for that very person (R-601, R-607); a name that may not be read is null and the number stands alone.
/// </summary>
public interface IRecordPeople
{
    /// <summary>The most records asked about at once: a page of a list.</summary>
    const int Most = 100;

    Task<PeopleResult> OfClaimsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    Task<PeopleResult> OfTripsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    Task<PeopleResult> OfLoansAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}
