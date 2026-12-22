using Erp.BuildingBlocks.Contracts.Security;

namespace Erp.Kernel.Contracts.Org;

/// <summary>
/// Currencies and exchange rates (S1.74c, FR-KRN-LOC-04). Reading the rate types and rates is the generated <c>ref.exchange_rate*.read</c>; currencies have no
/// generated API (their key is the code), so reading them is <see cref="CurrenciesRead"/>.
/// </summary>
public static class CurrencyPermissions
{
    public const string CurrenciesRead = "ref.currencies.read";
    public const string CurrenciesManage = "ref.currencies.manage";
    public const string RatesManage = "ref.exchange_rates.manage";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(CurrenciesRead, "ref", "permissions.ref.currencies.read", false),
        new(CurrenciesManage, "ref", "permissions.ref.currencies.manage", false),
        new(RatesManage, "ref", "permissions.ref.exchange_rates.manage", false),
    ];
}
