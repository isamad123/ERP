namespace Erp.Kernel.Infrastructure.Identity;

/// <summary>
/// The one check of what a person types into an account (G26, B114, R-3922; FR-ADM-USR-02, FR-KRN-INT-03): an e-mail address a message can be sent to and a time zone that exists. The form, the
/// interface and the file of users all save through <see cref="Access.AccountChangeInterceptor"/>, and the change of an address asks it too. A value that is stored already is not judged.
/// </summary>
public static class AccountValueRules
{
    public const string EmailInvalid = "errors.user.email_invalid";
    public const string TimeZoneInvalid = "errors.user.time_zone_invalid";
    private const int MaxEmailLength = 254;

    /// <summary>One plain address (<c>name@host</c>), without a display name, spaces or a list.</summary>
    public static bool IsEmail(string? email) =>
        email is { Length: > 0 and <= MaxEmailLength } && MimeKit.MailboxAddress.TryParse(email, out var parsed) && string.Equals(parsed.Address, email, StringComparison.Ordinal)
        && email.IndexOf('@', StringComparison.Ordinal) is var at && at > 0 && at < email.Length - 1;

    public static bool IsTimeZone(string? zone) => !string.IsNullOrWhiteSpace(zone) && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _);

    /// <summary>The key of the first wrong value; null for a value that was not changed (<c>null</c>).</summary>
    public static string? Problem(string? newEmail, string? newTimeZone) =>
        newEmail is not null && !IsEmail(newEmail) ? EmailInvalid : newTimeZone is not null && !IsTimeZone(newTimeZone) ? TimeZoneInvalid : null;
}
