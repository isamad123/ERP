using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Generated;

/// <summary>Database functions the HR queries call (hand-written part of the generated context; EF Core finds them by their attribute).</summary>
public sealed partial class HrmDbContext
{
    /// <summary>
    /// A jsonb value as PostgreSQL writes it (the same text a read of the column gives), so a query can group by a json column in the database (S1.52b, CR-130 b: the
    /// payroll costing reports add up lines by component and cost allocation). Built-in <c>concat</c> of one value is its text output.
    /// </summary>
    [DbFunction("concat", IsBuiltIn = true)]
    public static string JsonText(JsonDocument value) => throw new NotSupportedException("Only for queries translated to SQL.");
}
