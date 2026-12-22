using Microsoft.EntityFrameworkCore;

namespace Erp.Kernel.Infrastructure.Generated;

/// <summary>Database functions the kernel queries call (hand-written part of the generated context; EF Core finds them by their attribute).</summary>
public sealed partial class KernelDbContext
{
    /// <summary>The column as searches compare it (FR-KRN-LOC-08; SQL function <c>meta.search_fold</c>, the same folding as <c>ListSearch.Fold</c>).</summary>
    [DbFunction("search_fold", "meta")]
    public static string SearchFold(string text) => throw new NotSupportedException("Only for queries translated to SQL.");
}
