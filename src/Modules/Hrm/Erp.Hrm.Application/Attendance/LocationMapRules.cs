using System.Globalization;
using Erp.Kernel.Contracts.Geo;

namespace Erp.Hrm.Application.Attendance;

/// <summary>
/// The pure rules of the map of attendance events and of who sees a position (slice S1.64c Build items 13, 14 and 16; FR-HRM-ATT-67 to -73, -80, ROL-03; R-971, R-973,
/// R-974, R-979). No continuous tracking (FR-HRM-ATT-74 is Won't): a map answers event points only, either every punch of one day or, over a range, one point per person,
/// day and site; a range is at most <see cref="MaxRangeDays"/> days and an answer at most <see cref="MaxPoints"/> points.
/// </summary>
public static class LocationMapRules
{
    public const int MaxRangeDays = 31;
    public const int MaxPoints = 5000;

    /// <summary>The version of the acceptable-use text a viewer acknowledges before the first view of a position (R-975). A new text is a release change and asks again.</summary>
    public const int UseTextVersion = 1;

    public const string PrecisionSite = "site";
    public const string PrecisionGrid = "grid";
    public const string PrecisionExact = "exact";

    public const string RangeOrder = "errors.hrm.location.map.range_order";
    public const string RangeTooLong = "errors.hrm.location.map.range_too_long";
    public const string DateAndRange = "errors.hrm.location.map.date_and_range";
    public const string PrecisionInvalid = "errors.hrm.location.map.precision_invalid";
    public const string EvidencePermission = "errors.hrm.location.evidence_permission";
    public const string UseNotAcknowledged = "errors.hrm.location.use_not_acknowledged";
    public const string PurposeRequired = "errors.hrm.location.purpose_required";
    public const string PurposeTooLong = "errors.hrm.location.purpose_too_long";
    public const int MaxPurpose = 500;

    public static IReadOnlyList<string> Precisions { get; } = [PrecisionSite, PrecisionGrid, PrecisionExact];

    /// <summary>The days a map covers and whether it is one day (every punch) or a range (one point per person, day and site); an error key when the request is refused.</summary>
    public static (DateOnly From, DateOnly To, bool OneDay, string? Error) Range(DateOnly? date, DateOnly? from, DateOnly? to, DateOnly today)
    {
        if (date is { } day)
        {
            return from is null && to is null ? (day, day, true, null) : (day, day, true, DateAndRange);
        }

        var start = from ?? to ?? today;
        var end = to ?? from ?? today;
        if (end < start)
        {
            return (start, end, false, RangeOrder);
        }

        if (end.DayNumber - start.DayNumber + 1 > MaxRangeDays)
        {
            return (start, end, false, RangeTooLong);
        }

        return (start, end, start == end, null);
    }

    /// <summary>
    /// The precision of an answer (R-973): asked or, by default, <c>grid</c> for a holder of the evidence permission and <c>site</c> for everyone else; <c>grid</c> and
    /// <c>exact</c> are refused without the evidence permission (a map viewer sees only the verdict and the exception state, ATT-72).
    /// </summary>
    public static (string? Precision, string? Error) PrecisionFor(string? asked, bool evidence)
    {
        if (string.IsNullOrEmpty(asked))
        {
            return (evidence ? PrecisionGrid : PrecisionSite, null);
        }

        if (!Precisions.Contains(asked, StringComparer.Ordinal))
        {
            return (null, PrecisionInvalid);
        }

        return asked != PrecisionSite && !evidence ? (null, EvidencePermission) : (asked, null);
    }

    /// <summary>A purpose the viewer typed (trimmed): required while the company asks for one; never longer than <see cref="MaxPurpose"/>.</summary>
    public static (string? Purpose, string? Error) Purpose(string? typed, bool required)
    {
        var text = string.IsNullOrWhiteSpace(typed) ? null : typed.Trim();
        if (text is { Length: > MaxPurpose })
        {
            return (null, PurposeTooLong);
        }

        return text is null && required ? (null, PurposeRequired) : (text, null);
    }

    /// <summary>The centre of a stored grid cell (<c>"lat,lon"</c> rounded at write); null when the text is not a cell.</summary>
    public static GeoPoint? CellPoint(string? cell)
    {
        if (string.IsNullOrEmpty(cell))
        {
            return null;
        }

        var parts = cell.Split(',');
        return parts.Length == 2
            && decimal.TryParse(parts[0], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var lat)
            && decimal.TryParse(parts[1], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var lon)
            && lat is >= -90m and <= 90m && lon is >= -180m and <= 180m
                ? new GeoPoint(lat, lon)
                : null;
    }

    /// <summary>
    /// The kept copy of a position (R-979): rounded to the policy's <c>positionDecimals</c> when it sets one, else six decimals as captured. The verdict is always worked out on
    /// the position as sent; only the copy that is kept is coarser.
    /// </summary>
    public static GeoPoint Kept(GeoPoint position, int? decimals)
    {
        ArgumentNullException.ThrowIfNull(position);
        var places = decimals is { } d and >= 0 and <= 6 ? d : 6;
        return new GeoPoint(Math.Round(position.Latitude, places, MidpointRounding.AwayFromZero), Math.Round(position.Longitude, places, MidpointRounding.AwayFromZero));
    }

    /// <summary>What a view covered, for the access log (ids, dates and the precision only; never a value).</summary>
    public static string ViewScope(Guid companyId, DateOnly from, DateOnly to, Guid? siteId, Guid? unitId, Guid? employmentId, string precision) =>
        string.Create(CultureInfo.InvariantCulture,
            $"company={companyId:D};from={from:yyyy-MM-dd};to={to:yyyy-MM-dd}{(siteId is { } s ? $";site={s:D}" : string.Empty)}{(unitId is { } u ? $";unit={u:D}" : string.Empty)}{(employmentId is { } e ? $";employment={e:D}" : string.Empty)};precision={precision}");
}
