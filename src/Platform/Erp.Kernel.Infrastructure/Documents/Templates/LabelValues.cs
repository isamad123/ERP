namespace Erp.Kernel.Infrastructure.Documents.Templates;

/// <summary>
/// Values for a label printer: the characters that start a printer command (<c>^</c>, <c>~</c>) and control characters are taken out of every text, so a
/// name can never add a command (review S1.74 part c2 M5). The template's own commands are untouched.
/// </summary>
internal static class LabelValues
{
    public static IReadOnlyDictionary<string, object?> Safe(IReadOnlyDictionary<string, object?> values) =>
        values.ToDictionary(v => v.Key, v => Clean(v.Value), StringComparer.Ordinal);

    private static object? Clean(object? value) => value switch
    {
        string text => new string([.. text.Where(ch => ch is not ('^' or '~') && !char.IsControl(ch))]),
        IReadOnlyDictionary<string, object?> map => Safe(map),
        IEnumerable<object?> list => list.Select(Clean).ToList(),
        _ => value,
    };
}
