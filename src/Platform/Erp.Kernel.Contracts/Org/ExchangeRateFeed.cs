namespace Erp.Kernel.Contracts.Org;

/// <summary>One rate as a feed gives it: units of <see cref="ToCurrency"/> for one unit of <see cref="FromCurrency"/>.</summary>
public sealed record FeedRate(string FromCurrency, string ToCurrency, DateOnly RateDate, decimal Rate);

/// <summary>
/// The connector for automatic exchange rates (FR-KRN-LOC-04, R-1708). No feed ships and none is called in Release 1.1 (the connector manager is Release 1.2,
/// R-1650); rates are typed or imported. A feed added later gives rows that are stored like imported ones.
/// </summary>
public interface IExchangeRateFeed
{
    Task<IReadOnlyList<FeedRate>> RatesAsync(DateOnly asOf, CancellationToken cancellationToken);
}
