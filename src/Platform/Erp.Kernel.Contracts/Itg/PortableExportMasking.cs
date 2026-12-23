using System.Reflection;
using System.Text.Json;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>
/// The columns a module's shipped masking profile rules on: the product's own list of columns that hold people's values, so the portable export
/// treats them as sensitive whether or not the data design gave them a class (S1.74b2 review H3). A module registers its own.
/// </summary>
public sealed record PortableExportMasking(IReadOnlySet<string> Columns)
{
    public static PortableExportMasking Load(Assembly assembly, string resource)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"Missing masking profile {resource}.");
        using var profile = JsonDocument.Parse(stream);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in profile.RootElement.GetProperty("tables").EnumerateObject())
        {
            if (table.Value.TryGetProperty("columns", out var ruled))
            {
                columns.UnionWith(ruled.EnumerateObject().Select(c => $"{table.Name}.{c.Name}"));
            }
        }

        return new PortableExportMasking(columns);
    }
}
