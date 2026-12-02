using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compensation;

/// <summary>Set a grade's pay range from a date (slice S1.44a, FR-HRM-CMP-01). A later range ends the earlier one on that date; nothing is edited.</summary>
public sealed class BandRequest
{
    public Guid? CompanyId { get; init; }

    public Guid? GradeId { get; init; }

    public string? CurrencyCode { get; init; }

    public decimal? Minimum { get; init; }

    public decimal? Midpoint { get; init; }

    public decimal? Maximum { get; init; }

    public DateOnly? ValidFrom { get; init; }
}

public interface IBandService
{
    /// <summary>The ranges in force on a day (default today) per grade; grades without a range are listed apart. Salary class (GHR-06).</summary>
    Task<PeopleResult> ListAsync(Guid companyId, DateOnly? asOf, CancellationToken cancellationToken);

    Task<PeopleResult> SetAsync(BandRequest request, CancellationToken cancellationToken);

    /// <summary>Compa-ratio and range penetration per employee in the caller's data scope against the grade's band, for the pay of one fixed-amount component.</summary>
    Task<PeopleResult> ReportAsync(Guid companyId, Guid basisComponentId, DateOnly? asOf, Guid? gradeId, CancellationToken cancellationToken);
}
