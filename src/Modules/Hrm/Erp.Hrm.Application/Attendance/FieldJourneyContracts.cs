using System.Text.Json;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// An assignment of field journeys as HR writes it (slice S1.81a, CR-199 Part A): exactly one target (<see cref="TargetKind"/> with its employees, rule or unit) from
/// <see cref="ValidFrom"/> to the day before <see cref="ValidTo"/> (empty: until it is ended). <see cref="RowVersion"/> is the version changed, when this is a change.
/// </summary>
public sealed record FieldJourneyWrite(
    Guid? CompanyId,
    string? TargetKind,
    IReadOnlyList<Guid>? EmploymentIds,
    JsonElement? Rule,
    Guid? OrgUnitId,
    bool? IncludeSubUnits,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    string? Note,
    long? RowVersion = null);

/// <summary>The end of an assignment: the day after its last day, tomorrow at the earliest.</summary>
public sealed record FieldJourneyEnd(DateOnly? ValidTo, long? RowVersion);

/// <summary>
/// Who has a field journey (slice S1.81a; CR-199 Part A, R-1915 to R-1918, FR-XM-32): versions that never change, made by a holder of <c>hrm.field_journeys.manage</c> for others, never
/// for themselves, and approved by a second person when they cover more people than the company's number. Answers never hold a position.
/// </summary>
public interface IFieldJourneyAssignmentService
{
    Task<PeopleResult> ListAsync(Guid? companyId, bool includeEnded, CancellationToken cancellationToken);

    /// <summary>How many people an assignment would cover on its first day, who they are, and whether a second person is needed. Writes nothing.</summary>
    Task<PeopleResult> PreviewAsync(FieldJourneyWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(FieldJourneyWrite write, CancellationToken cancellationToken);

    /// <summary>The next version of the assignment that <paramref name="id"/> is the current version of.</summary>
    Task<PeopleResult> ChangeAsync(Guid id, FieldJourneyWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> EndAsync(Guid id, FieldJourneyEnd ending, CancellationToken cancellationToken);
}

/// <summary>A view of one person's journey: a day, or a range of at most 31 days; the precision and purpose as for the map of punches (S1.64c).</summary>
public sealed record FieldJourneyQuery(Guid? EmploymentId, DateOnly? Date, DateOnly? From, DateOnly? To, string? Precision, string? Purpose);

/// <summary>
/// The journeys themselves (slice S1.81a; CR-199 Part A, R-1919 to R-1925): the stops of the days an assignment covers, in time order, never a line. The person sees their own; a
/// holder of <c>hrm.field_journeys.read</c> sees time, verdict, site and task of the people in scope; positions need <c>hrm.location_evidence.read</c> behind the S1.64c gate. Every look
/// at somebody else's journey is written to the access log.
/// </summary>
public interface IFieldJourneyService
{
    Task<PeopleResult> JourneyAsync(FieldJourneyQuery query, CancellationToken cancellationToken);

    /// <summary>The people in the caller's scope whom an assignment covers on a day (today when empty).</summary>
    Task<PeopleResult> PeopleAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken);

    /// <summary>The caller's own journey of a day (today when empty).</summary>
    Task<PeopleResult> MineAsync(Guid? companyId, DateOnly? day, CancellationToken cancellationToken);
}
