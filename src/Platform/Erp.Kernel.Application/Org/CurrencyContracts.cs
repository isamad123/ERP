using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Org;

/// <summary>A currency as the customer sees it.</summary>
public sealed record CurrencyView(string Code, IReadOnlyDictionary<string, string> Name, string Symbol, int Decimals, decimal? RoundingIncrement, bool IsActive);

/// <summary>Adds or changes a currency; the code of an existing one is in the address.</summary>
public sealed record CurrencyRequest(string? Code, IReadOnlyDictionary<string, string> Name, string Symbol, int Decimals, decimal? RoundingIncrement, bool IsActive);

public sealed record RateTypeRequest(string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>A change of a rate type (S1.74d, FR-ADM-LOC-03, R-2079): its name, whether it is in use, and how often a rate is expected. The code never changes; a retired type keeps its rates and takes no new one.</summary>
/// <param name="Name">The names per language; English is required.</param>
/// <param name="IsActive">False retires it.</param>
/// <param name="ExpectedInterval">How often a rate is expected: <c>day</c>, <c>working_day</c> or <c>month</c>; null: the gap report does not check the type (R-2080). Nothing is assumed.</param>
/// <param name="ExpectedWeekdays">With <c>working_day</c> only: the weekdays, 1 (Monday) to 7 (Sunday).</param>
/// <param name="CalendarId">With <c>working_day</c> only: the holiday calendar whose public and religious holidays expect no rate.</param>
public sealed record RateTypeChange(IReadOnlyDictionary<string, string> Name, bool IsActive, string? ExpectedInterval = null, IReadOnlyList<int>? ExpectedWeekdays = null, Guid? CalendarId = null);

/// <summary>The rate gap report (FR-ADM-LOC-03): per rate type in use, each pair that has a rate of it and the expected intervals without one.</summary>
public sealed record RateGapReport(DateOnly From, DateOnly To, IReadOnlyList<RateGapType> Types);

/// <summary>One rate type of the report. <see cref="Checked"/> is false when the type names no expected interval: its pairs are then not listed, and nothing is said about them.</summary>
public sealed record RateGapType(Guid Id, string Code, IReadOnlyDictionary<string, string> Name, string? ExpectedInterval, bool Checked, IReadOnlyList<RateGapPair> Pairs);

public sealed record RateGapPair(string FromCurrency, string ToCurrency, int Expected, int Missing, IReadOnlyList<RateGap> Gaps);

public sealed record RateGap(DateOnly From, DateOnly To);

/// <summary>One rate; entering a rate for a type, pair and date that already has one supersedes it.</summary>
public sealed record ExchangeRateRequest(Guid RateTypeId, string FromCurrency, string ToCurrency, DateOnly RateDate, decimal Rate);

/// <summary>A row of an import that was refused: its row number in the file and the reason.</summary>
public sealed record RateImportProblem(int Row, string Error);

/// <summary>The outcome of an import: nothing is written when any row is refused.</summary>
public sealed record RateImportResult(AccessResult Result, int Imported, IReadOnlyList<RateImportProblem> Problems);

/// <summary>Currencies, rate types and exchange rates (FR-KRN-LOC-04, R-1708).</summary>
public interface ICurrencyService
{
    Task<IReadOnlyList<CurrencyView>?> CurrenciesAsync(CancellationToken cancellationToken);

    Task<AccessResult> SaveCurrencyAsync(string? code, CurrencyRequest request, CancellationToken cancellationToken);

    Task<AccessResult> CreateRateTypeAsync(RateTypeRequest request, CancellationToken cancellationToken);

    Task<AccessResult> ChangeRateTypeAsync(Guid id, RateTypeChange request, CancellationToken cancellationToken);

    Task<AccessResult> SetRateAsync(ExchangeRateRequest request, CancellationToken cancellationToken);

    /// <summary>A CSV or Excel file with the columns <c>rate_type</c> (code), <c>from</c>, <c>to</c>, <c>date</c> (yyyy-MM-dd) and <c>rate</c>.</summary>
    Task<RateImportResult> ImportRatesAsync(byte[] content, string fileName, CancellationToken cancellationToken);

    /// <summary>The same file from a rate source that sends it by itself (the scheduled file exchange, R-2081): the rates are marked as coming from a feed.</summary>
    Task<RateImportResult> ImportFeedAsync(byte[] content, string fileName, CancellationToken cancellationToken);

    /// <summary>The gaps between two dates, both included, for one rate type or all in use; the result is null when the caller may not read rates.</summary>
    Task<(AccessResult Result, RateGapReport? Report)> GapsAsync(Guid? rateTypeId, DateOnly firstDay, DateOnly lastDay, CancellationToken cancellationToken);
}
