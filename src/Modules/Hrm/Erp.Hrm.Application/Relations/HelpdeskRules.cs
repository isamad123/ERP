using System.Globalization;

namespace Erp.Hrm.Application.Relations;

/// <summary>Statuses, priorities and channels of an HR helpdesk ticket (slice S1.72c, FR-HRM-ERL-05, -08).</summary>
public static class HelpdeskCodes
{
    public const string Open = "open";
    public const string PendingRequester = "pending_requester";
    public const string Resolved = "resolved";
    public const string Closed = "closed";
    public const string Merged = "merged";

    public static IReadOnlyList<string> Priorities { get; } = ["low", "normal", "high", "urgent"];

    public static IReadOnlyList<string> Channels { get; } = ["web", "mobile", "hr"];

    public static IReadOnlyList<string> MessageKinds { get; } = ["requester", "agent", "internal", "system"];

    /// <summary>A ticket still being worked: it has a clock.</summary>
    public static bool IsLive(string status) => status is Open or PendingRequester;
}

/// <summary>
/// The moves of a ticket (slice S1.72c): open and pending_requester swap as the answer passes between the agent and the requester; either is resolved; a resolved ticket
/// is closed (by the requester's rating, an agent or the days passing) or reopened by the requester's answer; a closed or merged ticket never moves.
/// </summary>
public static class HelpdeskTransitions
{
    public static bool Allowed(string from, string to) => (from, to) switch
    {
        (HelpdeskCodes.Open, HelpdeskCodes.PendingRequester) => true,
        (HelpdeskCodes.PendingRequester, HelpdeskCodes.Open) => true,
        (HelpdeskCodes.Open or HelpdeskCodes.PendingRequester, HelpdeskCodes.Resolved) => true,
        (HelpdeskCodes.Resolved, HelpdeskCodes.Closed) => true,
        (HelpdeskCodes.Resolved, HelpdeskCodes.Open) => true,
        (HelpdeskCodes.Open or HelpdeskCodes.PendingRequester, HelpdeskCodes.Merged) => true,
        _ => false,
    };
}

/// <summary>
/// Service-level clocks (slice S1.72c, FR-HRM-ERL-05; ruling R-1452): the hours of a category are a parameter (no default, AS-4). On a <c>calendar</c> basis the clock runs round the
/// clock. On a <c>working</c> basis it stands still on the company's weekly-off days and holidays (a local day that is off adds nothing), so a request raised on Friday evening with a
/// 24-hour target is due on Monday evening. No working hours of the day are invented.
/// </summary>
public static class HelpdeskSla
{
    /// <summary>The most local days looked at, so a calendar of nothing but days off cannot loop for ever.</summary>
    public const int MaxDaysSearched = 4000;

    public static DateTimeOffset? DueAt(DateTimeOffset from, int hours, bool working, TimeZoneInfo zone, IReadOnlySet<DayOfWeek> off, IReadOnlySet<DateOnly> holidays)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(off);
        ArgumentNullException.ThrowIfNull(holidays);
        if (hours <= 0)
        {
            return null;
        }

        if (!working)
        {
            return from.AddHours(hours);
        }

        var remaining = TimeSpan.FromHours(hours);
        var at = from.ToUniversalTime();
        for (var i = 0; i < MaxDaysSearched; i++)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            var day = DateOnly.FromDateTime(local.DateTime);
            var nextMidnight = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            if (off.Contains(day.DayOfWeek) || holidays.Contains(day))
            {
                at = nextMidnight;
                continue;
            }

            var left = nextMidnight - at;
            if (remaining <= left)
            {
                return at + remaining;
            }

            remaining -= left;
            at = nextMidnight;
        }

        return null;
    }

    /// <summary>Whether a deadline was missed: the work was done after it, or it is not done and the deadline has passed.</summary>
    public static bool Missed(DateTimeOffset due, DateTimeOffset? doneAt, DateTimeOffset now) => doneAt is { } done ? done > due : now > due;
}

/// <summary>Percentages of the helpdesk reports as exact text (R-1136 style): integer arithmetic, four places, never a float.</summary>
public static class HelpdeskFigures
{
    public static string Rate(int part, int whole)
    {
        if (whole <= 0)
        {
            return "0.0000";
        }

        var scaled = (decimal)part * 100m / whole;
        return decimal.Round(scaled, 4, MidpointRounding.AwayFromZero).ToString("0.0000", CultureInfo.InvariantCulture);
    }

    /// <summary>The average of a satisfaction score as exact text, four places.</summary>
    public static string Average(int sum, int count) =>
        count <= 0 ? "0.0000" : decimal.Round((decimal)sum / count, 4, MidpointRounding.AwayFromZero).ToString("0.0000", CultureInfo.InvariantCulture);

    /// <summary>The age of an open ticket in whole days, for the ageing bands.</summary>
    public static int AgeDays(DateTimeOffset opened, DateTimeOffset now) => Math.Max(0, (int)Math.Floor((now - opened).TotalDays));

    /// <summary>The ageing band of a ticket: 0 to 1, 2 to 3, 4 to 7, 8 or more days.</summary>
    public static string Band(int ageDays) => ageDays switch { <= 1 => "0-1", <= 3 => "2-3", <= 7 => "4-7", _ => "8+" };
}

/// <summary>
/// The knowledge-base suggestion while a person types a subject (slice S1.72c item 15, "simple keyword match, no AI"): the words of at least three letters the subject shares with
/// an article's title and keywords, the article with most shared words first, ties broken by the more helpful votes then the code.
/// </summary>
public static class KbMatch
{
    public sealed record Candidate(string Code, string Title, string? Keywords, int HelpfulYes);

    public static IReadOnlyList<string> Suggest(string subject, IEnumerable<Candidate> candidates, int max)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var words = Words(subject);
        if (words.Count == 0 || max <= 0)
        {
            return [];
        }

        return candidates
            .Select(c => (c, Shared: Words(c.Title + " " + c.Keywords).Intersect(words, StringComparer.Ordinal).Count()))
            .Where(x => x.Shared > 0)
            .OrderByDescending(x => x.Shared)
            .ThenByDescending(x => x.c.HelpfulYes)
            .ThenBy(x => x.c.Code, StringComparer.Ordinal)
            .Take(max)
            .Select(x => x.c.Code)
            .ToList();
    }

    public static HashSet<string> Words(string? text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return set;
        }

        var current = new System.Text.StringBuilder();
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
                continue;
            }

            Flush(set, current);
        }

        Flush(set, current);
        return set;
    }

    private static void Flush(HashSet<string> set, System.Text.StringBuilder current)
    {
        if (current.Length >= 3)
        {
            set.Add(current.ToString());
        }

        current.Clear();
    }
}
