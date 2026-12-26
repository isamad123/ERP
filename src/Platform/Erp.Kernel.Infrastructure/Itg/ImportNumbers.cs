using System.Globalization;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>
/// Numbers in the files of the import centre (review S1.86 M3): a number that can be read in two ways, or that holds more than its field keeps, is refused with its reason and never guessed.
/// .NET's own reading takes a separator anywhere ("12,50" is 1250 to it), which would pay a hundred times too much. Pure.
/// </summary>
public static class ImportNumbers
{
    public const string NotANumber = "errors.import.not_a_number";
    public const string Ambiguous = "errors.import.number_ambiguous";
    public const string TooManyDecimals = "errors.import.too_many_decimals";
    public const string TooLarge = "errors.import.number_too_large";

    /// <summary>The digits before the decimal sign that the product keeps (<c>numeric(19,4)</c>).</summary>
    public const int MaxWholeDigits = 15;

    /// <summary>
    /// Reads a number with the separators of <paramref name="format"/>. Thousands are taken only as whole groups, international (1,250,000) or lakh (12,50,000).
    /// With <paramref name="commaMayBeDecimal"/> one single group ("12,500") is refused too: the file comes from a program that writes a decimal comma.
    /// </summary>
    public static (decimal? Value, string? Error) Read(string text, NumberFormatInfo format, bool commaMayBeDecimal = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(format);
        var t = text.Trim();
        var negative = t.StartsWith('-');
        if (negative || t.StartsWith('+'))
        {
            t = t[1..];
        }

        var parts = t.Split(format.NumberDecimalSeparator);
        if (parts.Length > 2 || (parts.Length == 2 && !parts[1].All(char.IsAsciiDigit)))
        {
            return (null, IsMadeOf(t, format) ? Ambiguous : NotANumber);
        }

        // A language whose groups are a space writes any of the three spaces.
        var group = format.NumberGroupSeparator;
        var whole = string.IsNullOrWhiteSpace(group) ? parts[0].Replace('\u00A0', ' ').Replace('\u202F', ' ') : parts[0];
        var groups = whole.Split(string.IsNullOrWhiteSpace(group) ? " " : group);
        if (groups.Any(g => !g.All(char.IsAsciiDigit)) || (whole.Length == 0 && (parts.Length == 1 || parts[1].Length == 0)))
        {
            return (null, NotANumber);
        }

        if (groups.Length > 1 && (!WholeGroups(groups) || (commaMayBeDecimal && groups.Length == 2 && parts.Length == 1)))
        {
            return (null, Ambiguous);
        }

        var digits = string.Concat(groups);
        if (digits.TrimStart('0').Length > MaxWholeDigits)
        {
            return (null, TooLarge);
        }

        return decimal.TryParse((negative ? "-" : string.Empty) + (digits.Length == 0 ? "0" : digits) + (parts.Length == 2 && parts[1].Length > 0 ? "." + parts[1] : string.Empty),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? (number, null) : (null, NotANumber);
    }

    /// <summary>The refusal of a number with more decimals than its column keeps (zeros at the end do not count), or null.</summary>
    public static string? Fits(decimal value, int? decimals) => decimals is { } d && decimal.Round(value, d) != value ? TooManyDecimals : null;

    /// <summary>1,250,000 or 12,50,000: the last group has three digits and the others all have three, or all two, after a shorter or equal first one.</summary>
    private static bool WholeGroups(string[] groups) =>
        groups[^1].Length == 3
        && (Middle(groups, 3) || Middle(groups, 2));

    private static bool Middle(string[] groups, int size) => groups[0].Length >= 1 && groups[0].Length <= size && groups.Skip(1).SkipLast(1).All(g => g.Length == size);

    private static bool IsMadeOf(string text, NumberFormatInfo format) =>
        text.Any(char.IsAsciiDigit) && text.All(c => char.IsAsciiDigit(c) || format.NumberDecimalSeparator.Contains(c, StringComparison.Ordinal) || format.NumberGroupSeparator.Contains(c, StringComparison.Ordinal));
}
