using Erp.Kernel.Contracts.Texts;

namespace Erp.Kernel.Infrastructure.Texts;

/// <summary>The kernel's master data a translator may name (S1.74c, FR-KRN-LOC-05).</summary>
public static class KernelTranslatableTables
{
    public static IReadOnlyList<TranslatableTable> All { get; } =
    [
        new("org.companies", SoftDeleted: true), new("org.branches", SoftDeleted: true), new("org.locations", SoftDeleted: true), new("org.org_units", SoftDeleted: true),
        new("org.org_unit_types"), new("org.org_hierarchies"), new("org.fiscal_calendars"), new("ref.banks"), new("ref.calendars"), new("ref.holidays"), new("ref.exchange_rate_types"),
    ];
}
