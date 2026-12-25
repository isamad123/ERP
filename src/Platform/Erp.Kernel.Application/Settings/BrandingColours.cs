using System.Globalization;

namespace Erp.Kernel.Application.Settings;

/// <summary>
/// The contrast rule of a customer's accent colours (S1.74a-r1, FR-KRN-TEN-08, ruling R-1254): WCAG 2.x relative luminance, and AA for normal text (4.5:1). The
/// accent must reach it against the light theme's shell background (the token <c>color-bg</c> of <c>web/packages/ui/tokens/tokens.json</c>, kept equal by a unit
/// test), and the text colour against the accent.
/// </summary>
public static class BrandingColours
{
    /// <summary>The light theme's <c>color-bg</c> token: the page a colour being saved is judged against.</summary>
    public const string ShellBackground = "#f3f5f9";

    /// <summary>
    /// The light theme's card surface, against which an already saved pair is still judged when it is served (S1.79d, R-2019): the page colour became
    /// darker with the redesign, and a saved colour is only judged against it when somebody saves it again.
    /// </summary>
    public const string CardSurface = "#ffffff";

    public const decimal Minimum = 4.5m;

    public const string TooLight = "errors.cfg.branding.accent_contrast";
    public const string TextContrast = "errors.cfg.branding.text_contrast";

    /// <summary>The contrast ratio of two #rrggbb colours, rounded down to two places (never rounded up past the limit).</summary>
    public static decimal Ratio(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        var ratio = (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        return Math.Floor((decimal)ratio * 100m) / 100m;
    }

    public static bool IsColour(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value[1..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The problem of a pair, or null: an accent alone is checked against the background, a pair also against each other.</summary>
    public static string? Problem(string? accent, string? text, string background = ShellBackground)
    {
        if (IsColour(accent) && Ratio(accent!, background) < Minimum)
        {
            return TooLight;
        }

        return IsColour(accent) && IsColour(text) && Ratio(accent!, text!) < Minimum ? TextContrast : null;
    }

    private static double Luminance(string colour)
    {
        if (!IsColour(colour))
        {
            throw new ArgumentException("A colour is #rrggbb in lower case.", nameof(colour));
        }

        double Channel(int start)
        {
            var c = int.Parse(colour.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(1)) + (0.7152 * Channel(3)) + (0.0722 * Channel(5));
    }
}
