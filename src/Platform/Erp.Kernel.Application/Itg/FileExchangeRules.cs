using System.Globalization;

namespace Erp.Kernel.Application.Itg;

/// <summary>
/// Pure rules of the scheduled file exchange (slice S1.74d, FR-KRN-INT-06, R-2070 to R-2076): which folders and names are allowed, which files are taken, what a delivered or
/// archived file is called, when an exchange runs and when a delivery is tried again. No clock, no file system, no database.
/// </summary>
public static class FileExchangeRules
{
    public const string ArchiveFolder = "archive";
    public const string Hourly = "hourly";

    /// <summary>The most files one inbound run takes; the rest wait for the next run.</summary>
    public const int MaxFilesPerRun = 50;

    private const int MaxFolderLength = 200;
    private const int MaxNameLength = 80;

    public static IReadOnlyList<string> Frequencies { get; } = [Hourly, .. ReportScheduleRules.Frequencies];

    /// <summary>The names a sender uses while it is still writing; such a file is left alone until it has its final name.</summary>
    private static readonly string[] Unfinished = [".tmp", ".part", ".partial", ".filepart", ".crdownload"];

    /// <summary>
    /// The folder as it is stored: segments joined by "/", without a slash at either end; an empty text means the customer's own folder itself. Null when it is not allowed: an absolute path, a drive,
    /// a step up ("..") or to itself ("."), a backslash, a control character, an empty segment, or the archive folder, which holds what was already taken.
    /// </summary>
    public static string? Folder(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        if (text.Length > MaxFolderLength || text.StartsWith('/') || text.StartsWith('~'))
        {
            return null;
        }

        var segments = text.TrimEnd('/').Split('/');
        return segments.All(IsSegment) && !segments.Any(s => string.Equals(s, ArchiveFolder, StringComparison.OrdinalIgnoreCase)) ? string.Join('/', segments) : null;
    }

    /// <summary>A plain file or folder name: no separator, no drive or stream colon, no control character, not "." or "..", no space or dot at its end.</summary>
    public static bool IsSegment(string? name) =>
        name is { Length: > 0 and <= 255 } && name is not ("." or "..") && !name.Any(ch => ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(ch))
        && name[^1] is not (' ' or '.') && name[0] != ' ';

    /// <summary>A pattern of file names such as <c>*.csv</c>: one name, with * for any text and ? for one character.</summary>
    public static bool IsPattern(string? pattern) =>
        pattern is { Length: > 0 and <= MaxNameLength } && pattern.Trim() == pattern && IsSegment(pattern.Replace('*', 'x').Replace('?', 'x'));

    /// <summary>True when an inbound run takes the file: a finished .csv or .xlsx file with a plain name that fits the pattern, without regard to case.</summary>
    public static bool Takes(string name, string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        return IsSegment(name) && name[0] != '.' && !Unfinished.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            && (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            && Fits(name.ToUpperInvariant(), pattern.ToUpperInvariant());
    }

    /// <summary>Wildcard match in time proportional to the two lengths' product (no regular expression, so no pattern can make it slow).</summary>
    private static bool Fits(string name, string pattern)
    {
        int n = 0, p = 0, star = -1, mark = 0;
        while (n < name.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = n;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == name[n]))
            {
                p++;
                n++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        return pattern[p..].All(ch => ch == '*');
    }

    /// <summary>The start of an outbound file name: a plain name without an extension of its own.</summary>
    public static bool IsBaseName(string? name) => name is { Length: > 0 and <= MaxNameLength } && name.Trim() == name && IsSegment(name) && name[0] != '.';

    /// <summary>The name of a delivered file: base, local date and time of the run, and the start of the run's id, so a repeated delivery of one run always has the same name and two runs never share one.</summary>
    public static string OutboundName(string baseName, DateTimeOffset dueAt, TimeZoneInfo zone, Guid runId, string format) =>
        string.Create(CultureInfo.InvariantCulture, $"{baseName}-{TimeZoneInfo.ConvertTime(dueAt, zone):yyyyMMdd-HHmm}-{Tail(runId)}.{format}");

    /// <summary>The name of an inbound file in the archive folder: the time it was taken and the run's id come first, so nothing there is ever replaced.</summary>
    public static string ArchiveName(string fileName, DateTimeOffset takenAt, Guid runId)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var name = fileName.Length <= 200 ? fileName : fileName[^200..];
        return string.Create(CultureInfo.InvariantCulture, $"{takenAt.UtcDateTime:yyyyMMddTHHmmssZ}-{Tail(runId)}-{name}");
    }

    /// <summary>
    /// The name a waiting file has while an exchange takes it. The rename claims it: what is read is what is archived, whatever its sender puts under the old name meanwhile. It fits no pattern, and it names the
    /// exchange, which finds its own again after a stop half way.
    /// </summary>
    public static string ClaimName(string fileName, Guid exchangeId) => $"{fileName}.{Tail(exchangeId)}{ClaimEnd}";

    /// <summary>The name a claimed file had, when this exchange claimed it; else null.</summary>
    public static string? ClaimedBy(string name, Guid exchangeId)
    {
        ArgumentNullException.ThrowIfNull(name);
        var end = $".{Tail(exchangeId)}{ClaimEnd}";
        return name.Length > end.Length && name.EndsWith(end, StringComparison.Ordinal) ? name[..^end.Length] : null;
    }

    private const string ClaimEnd = ".taking";

    /// <summary>The refusals that speak of the file itself: only such a file is put away as refused. Every other one (a scanner that does not answer, a lost right, a missing template) says nothing about it, so it stays.</summary>
    private static readonly string[] AboutTheFile =
    [
        "errors.import.empty_file", "errors.import.unsupported_file", "errors.import.too_large", "errors.import.too_many_rows", "errors.import.infected", "errors.import.header_missing",
    ];

    public static bool IsAboutTheFile(string errorKey) => AboutTheFile.Contains(errorKey, StringComparer.Ordinal);

    /// <summary>The end of a UUIDv7 is its random part; the start is the time, which two runs of one moment share.</summary>
    private static string Tail(Guid id) => id.ToString("N")[^12..];

    public static string? TimingProblem(string frequency, string runTime, int? weekday, int? monthDay) =>
        frequency == Hourly ? (ReportScheduleRules.TryParseTime(runTime, out _) ? null : "run_time") : ReportScheduleRules.TimingProblem(frequency, runTime, weekday, monthDay);

    /// <summary>The first run strictly after a moment. Hourly runs at the minute of the run time, every hour; the others follow the report schedules.</summary>
    public static DateTimeOffset NextRun(string frequency, string runTime, int? weekday, int? monthDay, TimeZoneInfo zone, DateTimeOffset after)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (frequency != Hourly)
        {
            return ReportScheduleRules.NextRun(frequency, runTime, weekday, monthDay, zone, after);
        }

        _ = ReportScheduleRules.TryParseTime(runTime, out var time);
        var local = TimeZoneInfo.ConvertTime(after, zone);
        var next = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, time.Minute, 0, local.Offset);
        return (next > after ? next : next.AddHours(1)).ToUniversalTime();
    }

    /// <summary>After a delivery that could not reach the server: the next try after 5, 30 and 120 minutes, then null (the run failed).</summary>
    public static DateTimeOffset? NextAttempt(int attempts, DateTimeOffset now) => attempts switch
    {
        1 => now.AddMinutes(5),
        2 => now.AddMinutes(30),
        3 => now.AddMinutes(120),
        _ => null,
    };

    /// <summary>
    /// A host key's SHA-256 fingerprint as <c>ssh-keygen -l</c> prints it (<c>SHA256:</c> and 43 base64 characters), without the prefix and padding; null when it is not one. An MD5 fingerprint is refused.
    /// </summary>
    public static string? Fingerprint(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            text = text[7..];
        }

        text = text.TrimEnd('=');
        return text.Length == 43 && Convert.TryFromBase64String(text + "=", new byte[32], out var written) && written == 32 ? text : null;
    }
}
