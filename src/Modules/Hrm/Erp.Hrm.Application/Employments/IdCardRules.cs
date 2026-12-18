using System.Security.Cryptography;

namespace Erp.Hrm.Application.Employments;

/// <summary>
/// Pure rules of ID cards (slice S1.73a instalment 2, FR-HRM-EMP-14, R-957): the statuses and what ends a card, the opaque reference the QR code holds, the address the QR
/// code opens and the three answers of the public verify endpoint. The reference is random and derived from no person value; nothing here reads a person.
/// </summary>
public static class IdCardRules
{
    public const string Issued = "issued";
    public const string Replaced = "replaced";
    public const string Lost = "lost";
    public const string Revoked = "revoked";

    /// <summary>What the public verify endpoint answers: nothing but one of these words (R-957; <c>expired</c> is the card's own end date, R-1152).</summary>
    public const string Valid = "valid";
    public const string NotFound = "not_found";
    public const string Expired = "expired";

    public const int ReferenceBytes = 24;
    public const int ReferenceLength = 32;
    public const int ReasonLength = 500;

    /// <summary>Statuses a person may give to an issued card (replaced is only ever the result of issuing its replacement).</summary>
    public static bool IsEndStatus(string? status) => status is Lost or Revoked;

    /// <summary>The reference text of a random byte string: URL-safe base64 without padding, 32 characters for 24 bytes.</summary>
    public static string ReferenceOf(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>A new random reference (the service calls this; tests give <see cref="ReferenceOf"/> their own bytes).</summary>
    public static string NewReference() => ReferenceOf(RandomNumberGenerator.GetBytes(ReferenceBytes));

    /// <summary>True for a text that can be a reference: the right length and only URL-safe characters (so a verify call never reaches the database with anything else).</summary>
    public static bool IsReference(string? text) =>
        text is { Length: ReferenceLength } && text.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    /// <summary>
    /// Whether a base address can be put in a QR code: an absolute https address with a host (review S1.73a L10: plain http, another scheme or an empty value is not; a card is
    /// not issued until the customer set one).
    /// </summary>
    public static bool IsVerifyBase(string? baseUrl)
    {
        var b = baseUrl?.Trim();
        return !string.IsNullOrEmpty(b) && Uri.TryCreate(b, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host)
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }

    /// <summary>
    /// The text the QR code holds: the verify address on the customer's base address (setting <c>hrm.idcard.verify_base_url</c>, no default). A base that is not an https address
    /// gives the bare reference (the service never prints a card then, review S1.73a L10).
    /// </summary>
    public static string QrContent(string? baseUrl, string reference) =>
        IsVerifyBase(baseUrl) ? baseUrl!.Trim().TrimEnd('/') + "/api/public/id-cards/" + reference : reference;

    /// <summary>The employment statuses in which a card may be in force (review S1.73a H1: a card of any other employment is answered <c>revoked</c>).</summary>
    public static bool IsCurrentEmployment(string? status, DateOnly? separationDate, DateOnly today) =>
        status is "pre_joining" or "active" or "on_notice" && (separationDate is null || separationDate >= today);

    /// <summary>
    /// The word the verify endpoint answers for a card of this status and end date on this company date. A card whose employment is no longer current (separated, cancelled or
    /// past its separation date) answers <c>revoked</c> even when its row was never ended (review S1.73a H1: covers cards issued before the fix and any path that missed the end).
    /// </summary>
    public static string VerifyAnswer(string status, DateOnly? validTo, bool hasFile, bool employmentCurrent, DateOnly today)
    {
        if (status != Issued || !hasFile)
        {
            return status == Issued ? NotFound : Revoked;
        }

        if (!employmentCurrent)
        {
            return Revoked;
        }

        return validTo is { } end && end < today ? Expired : Valid;
    }

    /// <summary>The last valid day from a start day and a number of months (the setting <c>hrm.idcard.validity_months</c>, no default: 0 means no end date).</summary>
    public static DateOnly? ValidToFrom(DateOnly issuedOn, int months) => months > 0 ? issuedOn.AddMonths(months).AddDays(-1) : null;

    public static bool IsLanguage(string? language) => language is "en" or "ur";
}

/// <summary>The end reasons the system writes on a card it ends itself (review S1.73a H1 and M3): codes, never a person's text.</summary>
public static class IdCardEndReasons
{
    /// <summary>The employment's separation took effect.</summary>
    public const string EmploymentEnded = "system:employment_ended";

    /// <summary>The employment was cancelled before it began (a transfer that was not approved).</summary>
    public const string HireCancelled = "system:hire_cancelled";

    /// <summary>The person's identity was erased.</summary>
    public const string IdentityErased = "system:identity_erased";
}
