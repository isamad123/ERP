using System.Text;
using System.Text.Json;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>One competency of a scorecard template: its code, its weight (positive) and its label in the languages of the template.</summary>
public sealed record Competency(string Code, decimal Weight, IReadOnlyDictionary<string, string> Label);

/// <summary>A scorecard template as the rules see it: its competencies and the rating scale.</summary>
public sealed record TemplateRule(IReadOnlyList<Competency> Competencies, int ScaleMin, int ScaleMax);

/// <summary>One submitted scorecard as the aggregate sees it.</summary>
public sealed record SubmittedCard(Guid InterviewerId, decimal Overall, string Recommendation, IReadOnlyDictionary<string, decimal> Ratings);

/// <summary>The combined view of the submitted scorecards of one application (REC-07): average, spread and the recommendations as they were given.</summary>
public sealed record ScoreAggregate(int Count, decimal? Average, decimal? Spread, IReadOnlyDictionary<string, decimal> ByCompetency, IReadOnlyDictionary<string, int> Recommendations);

/// <summary>Pure rules of scorecards (FR-HRM-REC-07, BR-13): template check, rating check, weighted result, aggregate. Decimal throughout, no number built in.</summary>
public static class ScorecardRules
{
    public const int MaxCompetencies = 30;
    public static readonly string[] Recommendations = ["strong_yes", "yes", "no", "strong_no"];

    /// <summary>Reads a template's competencies; null when they are not a valid list.</summary>
    public static IReadOnlyList<Competency>? ParseCompetencies(JsonElement? json)
    {
        if (json is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is 0 or > MaxCompetencies)
        {
            return null;
        }

        List<Competency> result = [];
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String
                || !PipelineRules.ValidCode(code.GetString()) || !item.TryGetProperty("weight", out var weight) || weight.ValueKind != JsonValueKind.Number
                || !weight.TryGetDecimal(out var w) || w <= 0 || w > 1000)
            {
                return null;
            }

            Dictionary<string, string> label = new(StringComparer.Ordinal);
            if (item.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in l.EnumerateObject())
                {
                    if (p.Name is not ("en" or "ur") || p.Value.ValueKind != JsonValueKind.String || (p.Value.GetString() ?? string.Empty).Length > 100)
                    {
                        return null;
                    }

                    label[p.Name] = p.Value.GetString()!;
                }
            }

            if (!label.TryGetValue("en", out var english) || string.IsNullOrWhiteSpace(english))
            {
                return null;
            }

            result.Add(new Competency(code.GetString()!, w, label));
        }

        return result.Select(c => c.Code).Distinct(StringComparer.Ordinal).Count() == result.Count ? result : null;
    }

    public static bool ValidScale(int min, int max) => min >= 0 && max > min && max <= 100;

    /// <summary>Whether a rating is on the template's scale (a whole number or a half step is the customer's choice: any decimal inside the scale is accepted).</summary>
    public static bool OnScale(TemplateRule template, decimal rating) => rating >= template.ScaleMin && rating <= template.ScaleMax;

    /// <summary>
    /// The weighted result of a complete set of ratings: the sum of rating times weight over the sum of weights, four places, half away from zero.
    /// Null when a competency is missing (a card is submitted only when every competency is rated).
    /// </summary>
    public static decimal? Overall(TemplateRule template, IReadOnlyDictionary<string, decimal> ratings)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(ratings);
        decimal total = 0;
        decimal weights = 0;
        foreach (var c in template.Competencies)
        {
            if (!ratings.TryGetValue(c.Code, out var rating))
            {
                return null;
            }

            total += rating * c.Weight;
            weights += c.Weight;
        }

        return weights == 0 ? null : decimal.Round(total / weights, 4, MidpointRounding.AwayFromZero);
    }

    /// <summary>Average of the submitted cards' results, the spread (highest less lowest), the average of each competency and the count of each recommendation.</summary>
    public static ScoreAggregate Aggregate(IReadOnlyList<SubmittedCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (cards.Count == 0)
        {
            return new ScoreAggregate(0, null, null, new Dictionary<string, decimal>(), new Dictionary<string, int>());
        }

        var average = decimal.Round(cards.Average(c => c.Overall), 4, MidpointRounding.AwayFromZero);
        var spread = cards.Max(c => c.Overall) - cards.Min(c => c.Overall);
        var byCompetency = cards.SelectMany(c => c.Ratings).GroupBy(r => r.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => decimal.Round(g.Average(x => x.Value), 4, MidpointRounding.AwayFromZero), StringComparer.Ordinal);
        var recommendations = cards.GroupBy(c => c.Recommendation, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return new ScoreAggregate(cards.Count, average, spread, byCompetency, recommendations);
    }

    /// <summary>
    /// Whether a reader may see the scorecards of others on an application. With blind scoring on, an interviewer sees none until their own card of the
    /// application is submitted (BR-13); a reader of all scores (HR, the recruiter) always may.
    /// </summary>
    public static bool MaySeeOthers(bool blind, bool readsAll, bool ownSubmitted) => readsAll || !blind || ownSubmitted;
}

/// <summary>An iCalendar (.ics) invitation for an interview (REC-06): plain text, no personal detail beyond what the sender chooses to put in the title.</summary>
public static class IcsWriter
{
    /// <summary>One event as a VCALENDAR document with CRLF line ends, folded at 75 octets; METHOD:PUBLISH (a calendar file the person adds, not a meeting request).</summary>
    public static string Event(string uid, DateTimeOffset stamp, DateTimeOffset starts, DateTimeOffset ends, string summary, string? location, string? description, string? url, bool cancelled = false)
    {
        StringBuilder sb = new();
        Line(sb, "BEGIN:VCALENDAR");
        Line(sb, "VERSION:2.0");
        Line(sb, "PRODID:-//ERP Platform//Recruitment//EN");
        Line(sb, "CALSCALE:GREGORIAN");
        Line(sb, "METHOD:" + (cancelled ? "CANCEL" : "PUBLISH"));
        Line(sb, "BEGIN:VEVENT");
        Line(sb, "UID:" + Clean(uid));
        Line(sb, "DTSTAMP:" + Utc(stamp));
        Line(sb, "DTSTART:" + Utc(starts));
        Line(sb, "DTEND:" + Utc(ends));
        Line(sb, "SUMMARY:" + Escape(summary));
        if (!string.IsNullOrWhiteSpace(location))
        {
            Line(sb, "LOCATION:" + Escape(location));
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            Line(sb, "DESCRIPTION:" + Escape(description));
        }

        if (!string.IsNullOrWhiteSpace(url))
        {
            Line(sb, "URL:" + Clean(url));
        }

        Line(sb, "STATUS:" + (cancelled ? "CANCELLED" : "CONFIRMED"));
        Line(sb, "END:VEVENT");
        Line(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    private static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string Clean(string value) => new([.. value.Where(c => !char.IsControl(c))]);

    /// <summary>Text values: backslash, semicolon, comma and line breaks escaped (RFC 5545 section 3.3.11); other control characters dropped.</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        StringBuilder sb = new();
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case ';': sb.Append("\\;"); break;
                case ',': sb.Append("\\,"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                default:
                    if (!char.IsControl(c))
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>A content line folded at 75 octets (continuation lines start with one space), ended by CRLF; never splits a character.</summary>
    private static void Line(StringBuilder sb, string line)
    {
        var bytes = 0;
        var first = true;
        foreach (var rune in line.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > (first ? 75 : 74))
            {
                sb.Append("\r\n ");
                bytes = 0;
                first = false;
            }

            sb.Append(rune.ToString());
            bytes += size;
        }

        sb.Append("\r\n");
    }
}
