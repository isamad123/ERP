namespace Erp.Hrm.Application.SelfService;

/// <summary>
/// How the phone's directory and global search match text (slice S1.71a; finding 6, CR-185): exact and prefix match, without regard to case, until Urdu and Arabic
/// normalisation (FR-KRN-LOC-08) is built.
/// </summary>
public static class DirectoryMatch
{
    /// <summary>The fewest characters a search needs (finding 4).</summary>
    public const int MinLength = 2;

    /// <summary>The longest search text read.</summary>
    public const int MaxLength = 60;

    /// <summary>A SQL LIKE pattern for "starts with", with the wildcard characters of the text escaped.</summary>
    public static string Pattern(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
    }

    /// <summary>The whole text, or one of its words, starts with the term.</summary>
    public static bool Starts(string? text, string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        if (string.IsNullOrWhiteSpace(text) || term.Length == 0)
        {
            return false;
        }

        return text.StartsWith(term, StringComparison.OrdinalIgnoreCase)
            || text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(w => w.StartsWith(term, StringComparison.OrdinalIgnoreCase));
    }
}
