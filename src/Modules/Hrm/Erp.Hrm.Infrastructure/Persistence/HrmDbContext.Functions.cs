using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Generated;

/// <summary>Database functions the HR queries call (hand-written part of the generated context; EF Core finds them by their attribute).</summary>
public sealed partial class HrmDbContext
{
    /// <summary>
    /// The part of a cost allocation the costing reports add up by (S1.52b, R-525; SQL function <c>hrm.pay_allocation_key</c>): without the assignment and branch when it
    /// has one share or none (the sum splits exactly however it is added up), whole when it has two or more (each is split and rounded as the finalized run's totals are).
    /// </summary>
    [DbFunction("pay_allocation_key", "hrm")]
    public static string AllocationKey(JsonDocument allocation) => throw new NotSupportedException("Only for queries translated to SQL.");

    /// <summary>The column as searches compare it (FR-KRN-LOC-08; SQL function <c>meta.search_fold</c>, the same folding as <c>ListSearch.Fold</c>).</summary>
    [DbFunction("search_fold", "meta")]
    public static string SearchFold(string text) => throw new NotSupportedException("Only for queries translated to SQL.");
}
