using System.Globalization;

namespace Erp.Hrm.Application.Compensation;

/// <summary>
/// Pure rules of salary bands (slice S1.44a, FR-HRM-CMP-01): compa-ratio is salary over midpoint, range penetration is (salary minus minimum) over (maximum minus
/// minimum), both in decimal and rounded half away from zero to four places. A band whose divisor is not positive gives no figure (never a guess).
/// </summary>
public static class BandRules
{
    public const string Below = "below";
    public const string Inside = "inside";
    public const string Above = "above";

    public static decimal? CompaRatio(decimal salary, decimal midpoint) =>
        midpoint > 0 ? decimal.Round(salary / midpoint, 4, MidpointRounding.AwayFromZero) : null;

    public static decimal? RangePenetration(decimal salary, decimal minimum, decimal maximum) =>
        maximum > minimum ? decimal.Round((salary - minimum) / (maximum - minimum), 4, MidpointRounding.AwayFromZero) : null;

    /// <summary>Below the minimum, inside the range (ends included) or above the maximum.</summary>
    public static string Position(decimal salary, decimal minimum, decimal maximum) =>
        salary < minimum ? Below : salary > maximum ? Above : Inside;

    /// <summary>The checks of a band (the database repeats them): non-negative, minimum &lt;= midpoint &lt;= maximum; the message key of the first failure, else null.</summary>
    public static string? Check(decimal minimum, decimal midpoint, decimal maximum) =>
        minimum < 0 ? "errors.hrm.comp.band_negative" : minimum > midpoint || midpoint > maximum ? "errors.hrm.comp.band_order" : null;

    public static string Text(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
