using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Positions;

/// <summary>A new job of the catalogue with its first version (slice S1.73a, FR-HRM-POS-07, R-960).</summary>
public sealed class JobCreateRequest
{
    public Guid? CompanyId { get; init; }

    /// <summary>The job's code, unique in the company (any case).</summary>
    public string? JobCode { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    public string? Responsibilities { get; init; }

    public string? Qualifications { get; init; }

    /// <summary>The customer's own competency codes with an optional level text.</summary>
    public IReadOnlyList<JobCompetency>? Competencies { get; init; }

    /// <summary>The first day of the first version (default: today).</summary>
    public DateOnly? ValidFrom { get; init; }
}

/// <summary>
/// A new version of a job from a date: the fields given replace the version in force, the rest is carried over, and the version in force ends the day before. A version
/// already in force is never edited (FR-XM-05). <see cref="ExpectedVersionNo"/> is the version number the caller read last.
/// </summary>
public sealed class JobVersionRequest
{
    public DateOnly? EffectiveDate { get; init; }

    public int? ExpectedVersionNo { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    public string? Responsibilities { get; init; }

    public string? Qualifications { get; init; }

    /// <summary>Replaces the whole list when given.</summary>
    public IReadOnlyList<JobCompetency>? Competencies { get; init; }

    /// <summary>Why this version was made.</summary>
    public string? Reason { get; init; }
}

/// <summary>Retire a job (no new versions, no new position names it) or bring it back.</summary>
public sealed class JobStatusRequest
{
    /// <summary><c>active</c> or <c>retired</c>.</summary>
    public string? Status { get; init; }

    public long? RowVersion { get; init; }
}

/// <summary>The job services (slice S1.73a instalment 2, FR-HRM-POS-07). Reads of the rows stay the generated <c>/api/hrm/jobs</c> and <c>/api/hrm/job-versions</c>.</summary>
public interface IJobService
{
    Task<PeopleResult> CreateAsync(JobCreateRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> NewVersionAsync(Guid jobId, JobVersionRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> SetStatusAsync(Guid jobId, JobStatusRequest request, CancellationToken cancellationToken);

    /// <summary>The job with the version in force on <paramref name="asOf"/> (default today) and every version, newest first.</summary>
    Task<PeopleResult> DescriptionAsync(Guid jobId, DateOnly? asOf, CancellationToken cancellationToken);

    /// <summary>The positions of the company that name the job, in force on <paramref name="asOf"/> (default today).</summary>
    Task<PeopleResult> PositionsAsync(Guid jobId, DateOnly? asOf, CancellationToken cancellationToken);
}
