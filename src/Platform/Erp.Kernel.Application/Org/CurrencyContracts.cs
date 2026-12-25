using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Org;

/// <summary>A currency as the customer sees it.</summary>
public sealed record CurrencyView(string Code, IReadOnlyDictionary<string, string> Name, string Symbol, int Decimals, decimal? RoundingIncrement, bool IsActive);

/// <summary>Adds or changes a currency; the code of an existing one is in the address.</summary>
public sealed record CurrencyRequest(string? Code, IReadOnlyDictionary<string, string> Name, string Symbol, int Decimals, decimal? RoundingIncrement, bool IsActive);

public sealed record RateTypeRequest(string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>A change of a rate type (S1.74d, FR-ADM-LOC-03, R-2079): its name, and whether it is in use. The code never changes; a retired type keeps its rates and takes no new one.</summary>
public sealed record RateTypeChange(IReadOnlyDictionary<string, string> Name, bool IsActive);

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
}
