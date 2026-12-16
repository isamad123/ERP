using System.Globalization;
using System.Text.RegularExpressions;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>Statuses of an offer (slice S1.66c).</summary>
public static class OfferCodes
{
    public const string Draft = "draft";
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Sent = "sent";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Expired = "expired";
    public const string Withdrawn = "withdrawn";
    public const string Superseded = "superseded";

    public const string Offered = "offered";
    public const string Hired = "hired";
    public const string PurposeOffer = "offer";
    public const string ReferenceConsent = "reference_check";
    public const string AcceptWords = "accept";
    public const string Accept = "accept";
    public const string Decline = "decline";

    /// <summary>The statuses in which the offer still counts as the application's live offer.</summary>
    public static readonly string[] Live = [Draft, Pending, Approved, Sent, Accepted];
}

/// <summary>
/// Pure rules of offers and retention (slice S1.66c; FR-HRM-REC-10, -11, BR-12): which status may follow which, what a line must look like, the retention date and the acceptance
/// words. No statutory value and no number of the product's own except the technical limits named here.
/// </summary>
public static partial class OfferRules
{
    public const int MaxLines = 30;
    public const int TextLength = 4000;
    public const int ReasonLength = 1000;

    /// <summary>Wrong one-time codes tried on one link in all, over its whole life; at the cap the link ends and a person must send a new one (S1.66d, review S1.66c L2, R-1315).</summary>
    public const int WrongCodesPerLink = 20;

    /// <summary>The floor of retention when the customer has set nothing (finding 6): stated in the privacy notice, never longer than a customer sets.</summary>
    public const int RetentionFloorDays = 30;

    /// <summary>The status moves the database also enforces (<c>hrm.tg_offers_rules</c>).</summary>
    public static bool CanMove(string from, string to) => (from, to) switch
    {
        (OfferCodes.Draft, OfferCodes.Pending or OfferCodes.Superseded) => true,
        (OfferCodes.Pending, OfferCodes.Approved or OfferCodes.Rejected or OfferCodes.Draft) => true,
        (OfferCodes.Approved, OfferCodes.Sent or OfferCodes.Withdrawn or OfferCodes.Superseded) => true,
        (OfferCodes.Sent, OfferCodes.Accepted or OfferCodes.Declined or OfferCodes.Expired or OfferCodes.Withdrawn or OfferCodes.Superseded) => true,
        (OfferCodes.Declined or OfferCodes.Expired or OfferCodes.Rejected, OfferCodes.Superseded) => true,
        _ => false,
    };

    /// <summary>An offer can be accepted only while it is sent and has not expired (the moment of expiry itself is expired).</summary>
    public static bool Acceptable(string status, DateTimeOffset expiresAt, DateTimeOffset now) => status == OfferCodes.Sent && now < expiresAt;

    /// <summary>The problems of the lines of an offer (field to key); empty when they are fine. Amounts have at most four decimals, codes are unique.</summary>
    public static Dictionary<string, string[]> CheckLines(IReadOnlyList<OfferLineWrite>? lines)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (lines is null || lines.Count == 0)
        {
            errors["lines"] = ["errors.hrm.offer.lines_required"];
            return errors;
        }

        if (lines.Count > MaxLines)
        {
            errors["lines"] = ["errors.hrm.offer.too_many_lines"];
            return errors;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var key = "lines[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            if (!ValidCode(l.ComponentCode) || !seen.Add(l.ComponentCode!))
            {
                errors[key + ".componentCode"] = ["errors.hrm.offer.component_invalid"];
            }

            if (l.Amount is not { } amount || amount <= 0 || decimal.Round(amount, 4) != amount || amount >= 1_000_000_000_000_000m)
            {
                errors[key + ".amount"] = ["errors.hrm.offer.amount_invalid"];
            }

            if (l.CurrencyCode is null || !CurrencyPattern().IsMatch(l.CurrencyCode))
            {
                errors[key + ".currencyCode"] = ["errors.hrm.offer.currency_invalid"];
            }

            if (l.Note is { Length: > 200 })
            {
                errors[key + ".note"] = ["errors.hrm.recruitment.invalid_value"];
            }
        }

        if (errors.Count == 0 && lines.Select(l => l.CurrencyCode).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            errors["lines"] = ["errors.hrm.offer.one_currency"];
        }

        return errors;
    }

    /// <summary>A pay component code: 1 to 40 characters, trimmed, no control character.</summary>
    public static bool ValidCode(string? code) => !string.IsNullOrEmpty(code) && code.Length <= 40 && code == code.Trim() && !code.Any(char.IsControl);

    /// <summary>The sum of the lines, the figure the finance threshold is compared with.</summary>
    public static decimal Total(IEnumerable<decimal> amounts) => amounts.Sum();

    /// <summary>Whether the finance approver's step applies: the total is at or above the threshold, or the customer has set no threshold (then every offer goes to finance: the safe reading of "no default").</summary>
    public static bool NeedsFinance(decimal total, decimal threshold) => threshold <= 0 || total >= threshold;

    /// <summary>The day after which a candidate who did not agree to the talent pool is anonymised: the later of the posting's close and the application's end plus the retention days (never fewer than the floor).</summary>
    public static DateTimeOffset RetentionDate(DateTimeOffset postingClosed, DateTimeOffset? applicationEnded, int configuredDays)
    {
        var days = configuredDays > 0 ? Math.Max(configuredDays, RetentionFloorDays) : RetentionFloorDays;
        var from = applicationEnded is { } ended && ended > postingClosed ? ended : postingClosed;
        return from.AddDays(days);
    }

    /// <summary>
    /// The day after which a candidate whose rejected or withdrawn application stands on a posting that never closes (no closing date and not closed) is anonymised: the application's own end plus
    /// the retention days, never fewer than the floor (S1.66d, review S1.66c L9, R-1320).
    /// </summary>
    public static DateTimeOffset RetentionDateOfEnded(DateTimeOffset applicationEnded, int configuredDays) => applicationEnded.AddDays(configuredDays > 0 ? Math.Max(configuredDays, RetentionFloorDays) : RetentionFloorDays);

    /// <summary>Whether the typed consent of an acceptance is the word of acceptance (case and spacing ignored).</summary>
    public static bool AcceptWordsMatch(string? typed) =>
        string.Equals(string.Join(' ', (typed ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)), OfferCodes.AcceptWords, StringComparison.OrdinalIgnoreCase)
        || string.Equals(string.Join(' ', (typed ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)), "i accept", StringComparison.OrdinalIgnoreCase);

    /// <summary>The token a link carries: 32 lower-case hexadecimal characters (128 random bits).</summary>
    public static bool IsToken(string? token) => token is { Length: 32 } && token.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyPattern();
}
