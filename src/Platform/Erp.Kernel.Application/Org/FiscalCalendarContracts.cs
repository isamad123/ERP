using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Org;

/// <summary>A new calendar of a company.</summary>
public sealed record FiscalCalendarRequest(Guid CompanyId, string Code, IReadOnlyDictionary<string, string> Name, string Pattern, int StartMonth, int AdjustmentPeriods);

/// <summary>A year to set up: its label, first day and, for week-based calendars, whether it has a 53rd week.</summary>
public sealed record FiscalYearRequest(int FiscalYear, DateOnly StartsOn, bool FiftyThreeWeeks);

/// <summary>Moves a period to another status; closing needs a reason.</summary>
public sealed record FiscalPeriodStatusRequest(string Status, string? Reason, long? RowVersion);

/// <summary>Fiscal calendars and periods (FR-KRN-ORG-05, R-1705).</summary>
public interface IFiscalCalendarService
{
    Task<AccessResult> CreateAsync(FiscalCalendarRequest request, CancellationToken cancellationToken);

    Task<AccessResult> GenerateYearAsync(Guid calendarId, FiscalYearRequest request, CancellationToken cancellationToken);

    Task<AccessResult> SetStatusAsync(Guid periodId, FiscalPeriodStatusRequest request, CancellationToken cancellationToken);
}
