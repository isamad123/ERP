using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Erp.Kernel.Application.ControlPlane.PushRelay;

/// <summary>
/// The wire protocol of the vendor's push relay (slice S1.77a Build item 1; FR-KRN-NTF-09; R-770 ruling 1, R-777). Shared by the relay and the on-premises
/// installation's adapter (S1.77b), so both sign and check exactly the same bytes. Every request carries four headers: the installation's key id, the time
/// (Unix seconds), a one-use nonce and an ECDSA P-256 / SHA-256 signature (IEEE P1363, base64) over <see cref="StringToSign"/>, which binds the method, the
/// path, the key, the time, the nonce and the SHA-256 of the body. No shared secret exists: the private key stays in the customer's secret store.
/// </summary>
public static partial class PushRelayProtocol
{
    public const string Version = "erp-push-relay-v1";
    public const string SendPath = "/api/push-relay/send";
    public const string RegisterPath = "/api/push-relay/installations";

    public const string KeyHeader = "X-Erp-Relay-Key";
    public const string TimeHeader = "X-Erp-Relay-Time";
    public const string NonceHeader = "X-Erp-Relay-Nonce";
    public const string SignatureHeader = "X-Erp-Relay-Signature";

    /// <summary>The largest body the relay reads: a registration carries the signed licence file (a few kilobytes); a send is far smaller.</summary>
    public const int MaxBodyBytes = 32 * 1024;

    /// <summary>The object identifier of the NIST P-256 curve, the only curve the relay accepts.</summary>
    private const string P256 = "1.2.840.10045.3.1.7";

    /// <summary>A key id chosen by the installation: 8 to 40 lower-case letters, digits and hyphens, starting with a letter or digit.</summary>
    public static bool IsKeyId(string? value) => value is not null && KeyIdPattern().IsMatch(value);

    /// <summary>A nonce: 16 to 40 letters, digits, hyphens and underscores (base64url of at least 12 random bytes).</summary>
    public static bool IsNonce(string? value) => value is not null && NoncePattern().IsMatch(value);

    /// <summary>The text an installation signs for one request (one line per part, the body as its SHA-256 in base64).</summary>
    public static string StringToSign(string method, string path, string keyId, long unixSeconds, string nonce, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(method);
        return string.Join('\n', Version, method.ToUpperInvariant(), path, keyId, unixSeconds.ToString(CultureInfo.InvariantCulture), nonce, Convert.ToBase64String(SHA256.HashData(body)));
    }

    /// <summary>
    /// The text the CURRENT key signs to hand the licence over to a new key (a rotation, R-779): the licence, the new key id and its public key, and the
    /// request's own time and nonce, so an endorsement cannot be replayed for another key or another request.
    /// </summary>
    public static string EndorsementToSign(string licenceCode, string newKeyId, ReadOnlySpan<byte> newPublicKey, long unixSeconds, string nonce) =>
        string.Join('\n', Version + "-endorse", licenceCode, newKeyId, Convert.ToBase64String(SHA256.HashData(newPublicKey)), unixSeconds.ToString(CultureInfo.InvariantCulture), nonce);

    /// <summary>Signs <paramref name="text"/> with the installation's key (the customer side; tests).</summary>
    public static byte[] Sign(ECDsa key, string text)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <summary>True when <paramref name="publicKey"/> (SubjectPublicKeyInfo, DER) is a P-256 key; anything else is refused at registration.</summary>
    public static bool IsP256PublicKey(ReadOnlySpan<byte> publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            return read == publicKey.Length && key.ExportParameters(false).Curve.Oid?.Value == P256;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="signature"/> is the P-256 key's signature of <paramref name="text"/>; a malformed key or signature is simply false.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, string text, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64 || !IsP256PublicKey(publicKey))
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(Encoding.UTF8.GetBytes(text), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Base64 text to bytes, or null when it is not base64 (never an exception).</summary>
    public static byte[]? FromBase64(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 4096)
        {
            return null;
        }

        var buffer = new byte[text.Length];
        return Convert.TryFromBase64String(text, buffer, out var written) ? buffer[..written] : null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{7,39}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex KeyIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{16,40}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NoncePattern();
}

/// <summary>One message as the relay hands it to the provider: exactly the R-717 fields and the customer's notification id.</summary>
public sealed record PushRelayMessage(Guid NotificationId, string Token, string TitleKey, string? Link, string Language);

/// <summary>A registration as the relay reads it (the licence file is checked by the relay's licence verifier, not here).</summary>
public sealed record PushRelayRegistrationBody(string Licence, string KeyId, byte[] PublicKey, string? ReplacesKeyId, byte[]? Endorsement);

/// <summary>The result of reading a body: the value, or the error key and the problems found (names of fields, never their values).</summary>
public sealed record PushRelayParse<T>(T? Value, string? Error, IReadOnlyList<string> Problems)
    where T : class;

internal static class PushRelayParse
{
    public static PushRelayParse<T> Ok<T>(T value)
        where T : class => new(value, null, []);

    public static PushRelayParse<T> Refused<T>(string error, IReadOnlyList<string> problems)
        where T : class => new(null, error, problems);
}

/// <summary>
/// The content limit of the relay (R-717, R-770 ruling 2): a send body is a JSON object with exactly the fields <see cref="SendFields"/>, each checked; any
/// other field, a field given twice, a nested value or a value out of shape refuses the whole request. The refusal names the field (or <c>unknown_field</c>),
/// never a value, so nothing of the message is echoed or logged.
/// </summary>
public static partial class PushRelayContent
{
    public static readonly IReadOnlyList<string> SendFields = ["notificationId", "token", "titleKey", "link", "language"];

    public static readonly IReadOnlyList<string> RegisterFields = ["licence", "keyId", "publicKey", "replacesKeyId", "endorsement"];

    /// <summary>A problem name for a field the protocol does not have.</summary>
    public const string UnknownField = "unknown_field";

    /// <summary>A problem name for a field given more than once.</summary>
    public const string DuplicateField = "duplicate_field";

    /// <summary>A problem name for a body that is not one JSON object.</summary>
    public const string NotAnObject = "not_an_object";

    public static PushRelayParse<PushRelayMessage> ParseSend(ReadOnlySpan<byte> body)
    {
        if (Fields(body, SendFields) is not { } fields)
        {
            return PushRelayParse.Refused<PushRelayMessage>(PushRelayErrors.ContentRefused, [NotAnObject]);
        }

        var problems = new List<string>(fields.Problems);
        var id = Text(fields.Values, "notificationId") is { } idText && Guid.TryParseExact(idText, "D", out var parsed) && parsed != Guid.Empty ? parsed : (Guid?)null;
        Need(id is not null, "notificationId");
        var token = Text(fields.Values, "token");
        Need(IsToken(token), "token");
        var title = Text(fields.Values, "titleKey");
        Need(IsTitleKey(title), "titleKey");
        var link = Text(fields.Values, "link");
        Need(fields.Values.TryGetValue("link", out var linkValue) && (linkValue.ValueKind == JsonValueKind.Null || (link is not null && IsLink(link))), "link");
        var language = Text(fields.Values, "language");
        Need(language is not null && LanguagePattern().IsMatch(language), "language");
        return problems.Count > 0
            ? PushRelayParse.Refused<PushRelayMessage>(PushRelayErrors.ContentRefused, problems)
            : PushRelayParse.Ok(new PushRelayMessage(id!.Value, token!, title!, link, language!));

        void Need(bool ok, string name)
        {
            if (!ok && !problems.Contains(name, StringComparer.Ordinal))
            {
                problems.Add(name);
            }
        }
    }

    public static PushRelayParse<PushRelayRegistrationBody> ParseRegistration(ReadOnlySpan<byte> body)
    {
        if (Fields(body, RegisterFields) is not { } fields)
        {
            return PushRelayParse.Refused<PushRelayRegistrationBody>(PushRelayErrors.ContentRefused, [NotAnObject]);
        }

        var problems = new List<string>(fields.Problems);
        var licence = Text(fields.Values, "licence");
        if (licence is not { Length: > 0 and <= 16 * 1024 })
        {
            problems.Add("licence");
        }

        var keyId = Text(fields.Values, "keyId");
        if (!PushRelayProtocol.IsKeyId(keyId))
        {
            problems.Add("keyId");
        }

        var publicKey = PushRelayProtocol.FromBase64(Text(fields.Values, "publicKey"));
        if (publicKey is null || !PushRelayProtocol.IsP256PublicKey(publicKey))
        {
            problems.Add("publicKey");
        }

        var replaces = Text(fields.Values, "replacesKeyId");
        var endorsementText = Text(fields.Values, "endorsement");
        var endorsement = endorsementText is null ? null : PushRelayProtocol.FromBase64(endorsementText);
        if ((replaces is null) != (endorsementText is null) || (replaces is not null && !PushRelayProtocol.IsKeyId(replaces)) || (endorsementText is not null && endorsement is null)
            || (fields.Values.TryGetValue("replacesKeyId", out var r) && r.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            || (fields.Values.TryGetValue("endorsement", out var e) && e.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
        {
            problems.Add("replacesKeyId");
        }

        return problems.Count > 0
            ? PushRelayParse.Refused<PushRelayRegistrationBody>(PushRelayErrors.ContentRefused, problems)
            : PushRelayParse.Ok(new PushRelayRegistrationBody(licence!, keyId!, publicKey!, replaces, endorsement));
    }

    /// <summary>A provider token: 1 to 4096 printable ASCII characters without spaces (the S1.61b rule of a registered token).</summary>
    public static bool IsToken(string? token) => token is { Length: > 0 and <= 4096 } && token.All(ch => ch is >= '!' and <= '~');

    /// <summary>
    /// A link inside the app as the notification catalogue writes it (review S1.77 L5): a lower-case path of at most 300 characters (letters, digits, hyphens,
    /// underscores) and at most one query value that is an id (<c>?letter=&lt;id&gt;</c>), so no name, amount or free text can ride in it.
    /// </summary>
    public static bool IsLink(string link) => link.Length is > 0 and <= 300 && LinkPattern().IsMatch(link);

    private sealed record Read(Dictionary<string, JsonElement> Values, List<string> Problems);

    /// <summary>The top-level fields of one JSON object; null when the body is not exactly one object. Unknown and repeated names become problems.</summary>
    private static Read? Fields(ReadOnlySpan<byte> body, IReadOnlyList<string> allowed)
    {
        if (body.Length is 0 or > PushRelayProtocol.MaxBodyBytes)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body.ToArray(), new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var problems = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!allowed.Contains(property.Name, StringComparer.Ordinal))
                {
                    if (!problems.Contains(UnknownField, StringComparer.Ordinal))
                    {
                        problems.Add(UnknownField);
                    }
                }
                else if (!values.TryAdd(property.Name, property.Value.Clone()) && !problems.Contains(DuplicateField, StringComparer.Ordinal))
                {
                    problems.Add(DuplicateField);
                }
            }

            return new Read(values, problems);
        }
    }

    private static string? Text(Dictionary<string, JsonElement> values, string name) =>
        values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The title key of a push: the catalogue's <c>notifications.push.</c> prefix and an event code (S1.61b <c>PushOutbox</c>), at most 120 characters.</summary>
    [GeneratedRegex(@"^notifications\.push\.[a-z0-9_]+(\.[a-z0-9_]+)*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TitleKeyPattern();

    [GeneratedRegex(@"^/([a-z0-9_-]+(/[a-z0-9_-]+)*)?(\?[a-z_]{1,40}=[0-9a-f-]{1,64})?$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LinkPattern();

    [GeneratedRegex("^[a-z]{2,3}(-[A-Za-z0-9]{2,4})?$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex LanguagePattern();

    /// <summary>A language code as the relay accepts it (<c>en</c>, <c>ur</c>, <c>en-US</c>); the customer's adapter checks it before sending (S1.77b).</summary>
    public static bool IsLanguage(string? language) => language is { Length: <= 8 } && LanguagePattern().IsMatch(language);

    /// <summary>At most 120 characters, as the app reads it (<c>readPush</c>).</summary>
    public static bool IsTitleKey(string? key) => key is { Length: <= 120 } && TitleKeyPattern().IsMatch(key);
}

/// <summary>Error keys of the push relay (problem titles; texts in the console's and the customer's catalogues).</summary>
public static class PushRelayErrors
{
    public const string NotConfigured = "errors.push_relay.not_configured";
    public const string SignatureMissing = "errors.push_relay.signature_missing";
    public const string SignatureInvalid = "errors.push_relay.signature_invalid";
    public const string TimeOutsideWindow = "errors.push_relay.time_outside_window";
    public const string Replayed = "errors.push_relay.replayed";
    public const string KeyUnknown = "errors.push_relay.key_unknown";
    public const string KeyRevoked = "errors.push_relay.key_revoked";
    public const string KeyTaken = "errors.push_relay.key_taken";
    public const string EndorsementRequired = "errors.push_relay.endorsement_required";
    public const string EndorsementInvalid = "errors.push_relay.endorsement_invalid";
    public const string LicenceInvalid = "errors.push_relay.licence_invalid";
    public const string LicenceOlder = "errors.push_relay.licence_older";
    public const string NotOnPremises = "errors.push_relay.not_on_premises";
    public const string NotLicensed = "errors.push_relay.not_licensed";
    public const string LicenceExpired = "errors.push_relay.licence_expired";
    public const string LicenceBlocked = "errors.push_relay.licence_blocked";
    public const string ContentRefused = "errors.push_relay.content_refused";
    public const string LimitsNotSet = "errors.push_relay.limits_not_set";
    public const string RateLimited = "errors.push_relay.rate_limited";
    public const string InProgress = "errors.push_relay.in_progress";
    public const string ProviderUnavailable = "errors.push_relay.provider_unavailable";

    /// <summary>No key of the licence is in use and no registration window is open for it (review S1.77 H1, R-779).</summary>
    public const string RegistrationClosed = "errors.push_relay.registration_closed";

    /// <summary>The licence the relay holds must be presented again: the vendor issued a newer one, or the last check is older than the maximum age (review S1.77 M1).</summary>
    public const string LicenceStale = "errors.push_relay.licence_stale";
}

/// <summary>
/// A relay licence as a send sees it: the newest presented licence's facts and its signing key's state, and, when this control plane holds the vendor's own
/// record of the customer's entitlement, that record's version, add-on and end date (null when there is none).
/// </summary>
public sealed record PushRelayLicenceState(bool Blocked, bool SigningKeyUsable, int Version, bool MobileApps, DateOnly? EndsOn, DateTimeOffset CheckedAt,
    int? IssuedVersion, bool? IssuedMobileApps, DateOnly? IssuedEndsOn);

/// <summary>Outcome codes of a delivery record and of the relay's answer (<c>cp.push_relay_deliveries.outcome_code</c>).</summary>
public static class PushRelayOutcomes
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string InvalidToken = "invalid_token";
    public const string Unregistered = "unregistered";
    public const string Retry = "retry";

    /// <summary>An outcome after which the same notification id is answered from the record and never sent again.</summary>
    public static bool IsFinal(string outcome) => outcome is Delivered or InvalidToken or Unregistered;
}

/// <summary>The windows the relay counts per licence (<c>cp.push_relay_usage.window_kind</c>).</summary>
public static class PushRelayWindows
{
    public const string Minute = "minute";
    public const string Day = "day";

    public static DateTimeOffset StartOf(string kind, DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return kind switch
        {
            Minute => new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero),
            Day => new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown window."),
        };
    }

    /// <summary>Seconds until the window of <paramref name="kind"/> that holds <paramref name="now"/> ends (at least 1), for <c>Retry-After</c>.</summary>
    public static int SecondsLeft(string kind, DateTimeOffset now)
    {
        var end = StartOf(kind, now) + (kind == Minute ? TimeSpan.FromMinutes(1) : TimeSpan.FromDays(1));
        return Math.Max(1, (int)Math.Ceiling((end - now).TotalSeconds));
    }
}

/// <summary>
/// The pure decisions of the relay (R-770 rulings 1 and 3, R-777 to R-781): the time window, the usable key, the licence, and the limits. No number has a
/// default here: limits and the window come from settings, and an unset one refuses (ruling 3: "unset means the relay refuses and says so").
/// </summary>
public static class PushRelayRules
{
    /// <summary>
    /// How long a replaced key keeps working after its successor was registered (R-779): long enough for requests already signed with it, short enough that a
    /// rotated key soon stops. A fixed product rule, not a setting.
    /// </summary>
    public static readonly TimeSpan KeyOverlap = TimeSpan.FromHours(1);

    /// <summary>
    /// The licence deployment claim (<c>claims.deployment</c> of a presented licence) that may use the relay: on-premises installations only (R-770, R-781; SaaS
    /// customers send directly). This reads a fact of the licence the relay was handed, an entitlement, never the flavour of the installation running this
    /// code (NFR-20: no product code branches on its own deployment).
    /// </summary>
    public const string RelayDeployment = "on_prem";

    /// <summary>True when a presented licence's deployment claim may use the relay.</summary>
    public static bool MayUseRelay(string? licenceDeployment) => string.Equals(licenceDeployment, RelayDeployment, StringComparison.Ordinal);

    /// <summary>The longest time window the relay accepts as a setting (a longer one would keep nonces, and the replay risk, for too long).</summary>
    public const int MaxWindowSeconds = 900;

    /// <summary>True when the request's time is within <paramref name="windowSeconds"/> of the relay's clock, either side.</summary>
    public static bool IsFresh(long unixSeconds, DateTimeOffset now, int windowSeconds) =>
        Math.Abs(now.ToUnixTimeSeconds() - unixSeconds) <= windowSeconds;

    /// <summary>The key's state now: usable, revoked, or retired (its overlap window after a rotation is over).</summary>
    public static string? KeyRefusal(DateTimeOffset? revokedAt, DateTimeOffset? retiresAt, DateTimeOffset now) =>
        revokedAt is not null || (retiresAt is { } end && now >= end) ? PushRelayErrors.KeyRevoked : null;

    /// <summary>
    /// The licence refusal, or null: a blocked licence, a licence without the <c>mobile.apps</c> add-on, or one past its end date (the day after it ends, in UTC)
    /// is refused (ruling 3; R-771: relay use stops with the licence).
    /// </summary>
    public static string? LicenceRefusal(bool blocked, bool mobileApps, DateOnly? endsOn, DateTimeOffset now) =>
        blocked ? PushRelayErrors.LicenceBlocked
        : !mobileApps ? PushRelayErrors.NotLicensed
        : endsOn is { } end && DateOnly.FromDateTime(now.UtcDateTime) > end ? PushRelayErrors.LicenceExpired
        : null;

    /// <summary>
    /// How long a licence check holds (review S1.77 M1): the installation presents its licence again at every licence refresh (S1.77b); after this long without
    /// one the relay stops sending for it. A fixed product rule, like <see cref="KeyOverlap"/>.
    /// </summary>
    public static readonly TimeSpan LicenceMaxAge = TimeSpan.FromDays(7);

    /// <summary>
    /// The refusal of a send for the licence as it stands now, or null (review S1.77 M1, ruling 3, R-771): blocked; the vendor key that signed the licence is
    /// revoked or out of its validity; the vendor has since issued a newer version (its record in this control plane), or the last check is older than
    /// <see cref="LicenceMaxAge"/>; no <c>mobile.apps</c> in the presented licence or in the vendor's record; ended by either end date.
    /// </summary>
    public static string? SendRefusal(PushRelayLicenceState s, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Blocked)
        {
            return PushRelayErrors.LicenceBlocked;
        }

        if (!s.SigningKeyUsable)
        {
            return PushRelayErrors.LicenceInvalid;
        }

        if ((s.IssuedVersion is { } issued && issued > s.Version) || now - s.CheckedAt > LicenceMaxAge)
        {
            return PushRelayErrors.LicenceStale;
        }

        var ends = s.IssuedEndsOn is { } issuedEnd && (s.EndsOn is null || issuedEnd < s.EndsOn) ? issuedEnd : s.EndsOn;
        return LicenceRefusal(false, s.MobileApps && s.IssuedMobileApps != false, ends, now);
    }

    /// <summary>The limits in force for a licence: its own raised limits, else the relay's settings; null when either is not set (the relay then refuses).</summary>
    public static (int PerMinute, int PerDay)? Limits(int? licencePerMinute, int? licencePerDay, int? settingPerMinute, int? settingPerDay) =>
        (licencePerMinute ?? settingPerMinute, licencePerDay ?? settingPerDay) is ({ } minute and > 0, { } day and > 0) ? (minute, day) : null;
}
