using System.Text;
using System.Text.Json;
using Erp.Kernel.Contracts.Sync;

namespace Erp.Kernel.Application.ControlPlane.PushRelay;

/// <summary>
/// What the customer's installation knows about its relay, as one word (slice S1.77b item 7; R-1090): the system health screen shows it and the operator command
/// <c>push relay status</c> prints it. <see cref="Ok"/> is the only healthy word.
/// </summary>
public static class PushRelayClientHealth
{
    /// <summary>The relay answered and delivered, or the licence was accepted.</summary>
    public const string Ok = "ok";

    /// <summary>The relay did not answer (network, time-out, a server error, a wrong address): the breaker counts it, messages stay queued.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>No key was registered on this installation yet (or the key is waiting for the relay to accept it): nothing is sent.</summary>
    public const string NotRegistered = "not_registered";

    /// <summary>The relay says this installation's key is revoked or retired: nothing is sent and nothing registers by itself (review S1.77 H1, R-779).</summary>
    public const string KeyRevoked = "key_revoked";

    /// <summary>The relay refuses the licence (no <c>mobile.apps</c>, ended, blocked, unusable signing key).</summary>
    public const string LicenceRefused = "licence_refused";

    /// <summary>The relay has not seen the licence for 7 days or a newer one exists: the licence refresh presents it again.</summary>
    public const string LicenceStale = "licence_stale";

    /// <summary>The relay refuses the signature, the time or the key id: a wrong clock, a key that was never registered or another key.</summary>
    public const string SignatureRefused = "signature_refused";

    /// <summary>The licence spent its minute or day limit at the relay.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>The relay is up but its provider (Firebase) is not, or the relay has no limits or no provider set: messages are tried again.</summary>
    public const string ProviderUnavailable = "provider_unavailable";

    /// <summary>A key is registered at the relay only through a window the vendor opens on the console (review S1.77 H1).</summary>
    public const string RegistrationClosed = "registration_closed";

    /// <summary>True for the words that need a person (not the ones that heal by themselves).</summary>
    public static bool NeedsPerson(string health) => health is KeyRevoked or LicenceRefused or SignatureRefused or RegistrationClosed or NotRegistered;
}

/// <summary>The meaning of one answer of the relay for the adapter: what to tell the push queue, what the installation's health is, and whether the relay was reached.</summary>
/// <param name="Delivery">The answer for the S1.61b queue (never <c>Delivered</c> unless the relay says so).</param>
/// <param name="Health">One of <see cref="PushRelayClientHealth"/>.</param>
/// <param name="Reached">False when the relay itself was not reached: the breaker counts a failure. True for every answer of the relay, a refusal included.</param>
public sealed record PushRelayClientVerdict(PushDelivery Delivery, string Health, bool Reached);

/// <summary>
/// The customer side of the relay protocol, pure (slice S1.77b item 7; R-1090 to R-1093): the body of a send (exactly the five fields of R-717 and nothing
/// else), what is sent when a field would be refused, and the meaning of every answer of the relay. The signing is <see cref="PushRelayProtocol"/>, the same
/// code the relay verifies with.
/// </summary>
public static class PushRelayClientRules
{
    /// <summary>The generic title key (catalogue text <c>notifications.push.generic</c>): used when a message carries a title key the relay would refuse.</summary>
    public const string GenericTitleKey = "notifications.push.generic";

    /// <summary>The language sent when the message's own is not a language code.</summary>
    public const string FallbackLanguage = "en";

    /// <summary>What the adapter sends for <paramref name="message"/>, or the reason none is: an invalid token ends (<c>InvalidToken</c>), as the relay would say.</summary>
    public static PushRelayPrepared Prepare(PushMessage message, Guid notificationId)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!PushRelayContent.IsToken(message.Token))
        {
            return PushRelayPrepared.TokenInvalid;
        }

        // R-1091: a title key, link or language the relay would refuse is replaced by the generic one, dropped or the fallback; the notification still arrives, and the
        // app opens its home. Nothing outside the five fields ever leaves the installation (R-717).
        var title = PushRelayContent.IsTitleKey(message.TitleKey) ? message.TitleKey : GenericTitleKey;
        var link = message.Link is { } l && PushRelayContent.IsLink(l) ? l : null;
        var language = PushRelayContent.IsLanguage(message.Language) ? message.Language : FallbackLanguage;
        return new PushRelayPrepared(new PushRelayMessage(notificationId, message.Token, title, link, language));
    }

    /// <summary>The body of <c>POST /api/push-relay/send</c>: one JSON object with exactly the five fields of <see cref="PushRelayContent.SendFields"/>.</summary>
    public static byte[] SendBody(PushRelayMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("notificationId", message.NotificationId.ToString("D"));
            json.WriteString("token", message.Token);
            json.WriteString("titleKey", message.TitleKey);
            if (message.Link is null)
            {
                json.WriteNull("link");
            }
            else
            {
                json.WriteString("link", message.Link);
            }

            json.WriteString("language", message.Language);
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The body of <c>POST /api/push-relay/installations</c>: the licence file, the key id and public key, and for a rotation the key replaced and its endorsement.</summary>
    public static byte[] RegistrationBody(string licenceFile, string keyId, byte[] publicKey, string? replacesKeyId, byte[]? endorsement)
    {
        ArgumentException.ThrowIfNullOrEmpty(licenceFile);
        ArgumentNullException.ThrowIfNull(publicKey);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("licence", licenceFile);
            json.WriteString("keyId", keyId);
            json.WriteString("publicKey", Convert.ToBase64String(publicKey));
            if (replacesKeyId is null || endorsement is null)
            {
                json.WriteNull("replacesKeyId");
                json.WriteNull("endorsement");
            }
            else
            {
                json.WriteString("replacesKeyId", replacesKeyId);
                json.WriteString("endorsement", Convert.ToBase64String(endorsement));
            }

            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// The meaning of the relay's answer to a send (R-1092). <paramref name="status"/> is the HTTP status, <paramref name="error"/> the problem title (an error key) or
    /// null, <paramref name="outcome"/> the outcome word of a 200, <paramref name="problems"/> the names of refused fields. A relay that answers something this
    /// does not know is treated as not reached: the safe choice is to try again later.
    /// </summary>
    public static PushRelayClientVerdict Read(int status, string? error, string? outcome, IReadOnlyCollection<string>? problems)
    {
        if (status == 200 && error is null)
        {
            return outcome switch
            {
                PushRelayOutcomes.Delivered => new(PushDelivery.Delivered, PushRelayClientHealth.Ok, true),
                PushRelayOutcomes.InvalidToken => new(PushDelivery.InvalidToken, PushRelayClientHealth.Ok, true),
                PushRelayOutcomes.Unregistered => new(PushDelivery.Unregistered, PushRelayClientHealth.Ok, true),
                PushRelayOutcomes.Retry => new(PushDelivery.Retry, PushRelayClientHealth.ProviderUnavailable, true),
                _ => new(PushDelivery.Retry, PushRelayClientHealth.Unreachable, false),
            };
        }

        return error switch
        {
            PushRelayErrors.KeyRevoked => new(PushDelivery.Retry, PushRelayClientHealth.KeyRevoked, true),
            PushRelayErrors.KeyUnknown or PushRelayErrors.SignatureInvalid or PushRelayErrors.SignatureMissing or PushRelayErrors.TimeOutsideWindow or PushRelayErrors.Replayed
                => new(PushDelivery.Retry, PushRelayClientHealth.SignatureRefused, true),
            PushRelayErrors.LicenceStale => new(PushDelivery.Retry, PushRelayClientHealth.LicenceStale, true),
            PushRelayErrors.NotLicensed or PushRelayErrors.LicenceExpired or PushRelayErrors.LicenceBlocked or PushRelayErrors.LicenceInvalid or PushRelayErrors.NotOnPremises
                => new(PushDelivery.Retry, PushRelayClientHealth.LicenceRefused, true),
            PushRelayErrors.RateLimited => new(PushDelivery.Retry, PushRelayClientHealth.RateLimited, true),
            PushRelayErrors.InProgress => new(PushDelivery.Retry, PushRelayClientHealth.Ok, true),
            PushRelayErrors.ProviderUnavailable or PushRelayErrors.LimitsNotSet or PushRelayErrors.NotConfigured => new(PushDelivery.Retry, PushRelayClientHealth.ProviderUnavailable, true),
            // Only the token can be wrong here (the adapter replaced everything else): a refused token is a token that ends.
            PushRelayErrors.ContentRefused when problems is not null && problems.Contains("token", StringComparer.Ordinal) => new(PushDelivery.InvalidToken, PushRelayClientHealth.Ok, true),
            PushRelayErrors.ContentRefused => new(PushDelivery.Retry, PushRelayClientHealth.ProviderUnavailable, true),
            _ => new(PushDelivery.Retry, PushRelayClientHealth.Unreachable, false),
        };
    }

    /// <summary>
    /// The health word after a registration answer (R-1093). A 200 or 201 is <see cref="PushRelayClientHealth.Ok"/>; the relay's refusals name what is wrong; an answer
    /// this does not know is unreachable.
    /// </summary>
    public static string ReadRegistration(int status, string? error) =>
        status is 200 or 201 && error is null ? PushRelayClientHealth.Ok
        : error switch
        {
            PushRelayErrors.RegistrationClosed => PushRelayClientHealth.RegistrationClosed,
            PushRelayErrors.EndorsementRequired or PushRelayErrors.EndorsementInvalid or PushRelayErrors.KeyTaken => PushRelayClientHealth.RegistrationClosed,
            PushRelayErrors.KeyRevoked => PushRelayClientHealth.KeyRevoked,
            PushRelayErrors.SignatureInvalid or PushRelayErrors.SignatureMissing or PushRelayErrors.TimeOutsideWindow or PushRelayErrors.Replayed or PushRelayErrors.KeyUnknown
                => PushRelayClientHealth.SignatureRefused,
            PushRelayErrors.LicenceStale or PushRelayErrors.LicenceOlder => PushRelayClientHealth.LicenceStale,
            PushRelayErrors.NotLicensed or PushRelayErrors.LicenceExpired or PushRelayErrors.LicenceBlocked or PushRelayErrors.LicenceInvalid or PushRelayErrors.NotOnPremises
                => PushRelayClientHealth.LicenceRefused,
            PushRelayErrors.RateLimited or PushRelayErrors.ProviderUnavailable or PushRelayErrors.LimitsNotSet or PushRelayErrors.NotConfigured => PushRelayClientHealth.ProviderUnavailable,
            _ => PushRelayClientHealth.Unreachable,
        };

    /// <summary>
    /// True when the relay <b>accepted</b> the registration (review S1.77b M1): 200 or 201, or the 403 the relay answers when it registered the key but the
    /// licence no longer carries the add-on or has ended (the problem then holds the registration as <c>result</c> with the key id). Such a key is the installation's
    /// key; only the licence is refused.
    /// </summary>
    public static bool RegistrationAccepted(int status, string? text, string keyId)
    {
        if (status is 200 or 201)
        {
            return true;
        }

        if (status != 403 || string.IsNullOrEmpty(text) || text.Length > 16 * 1024)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("keyId", out var id) && id.ValueKind == JsonValueKind.String && string.Equals(id.GetString(), keyId, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The seconds the relay asks to wait, within one hour; null when it asked nothing sensible.</summary>
    public static int? RetryAfter(string? header) =>
        int.TryParse(header, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 3600 ? seconds : null;

    /// <summary>The problem title and the refused field names of a problem answer (JSON), or nulls when the text is not one; only these two are read, nothing else is kept.</summary>
    public static (string? Error, IReadOnlyList<string> Problems) ReadProblem(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 16 * 1024)
        {
            return (null, []);
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, []);
            }

            var error = root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String && title.GetString() is { Length: > 0 and <= 120 } t && IsKey(t) ? t : null;
            var problems = new List<string>();
            if (root.TryGetProperty("problems", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray().Take(20))
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 and <= 40 } name && name.All(ch => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_'))
                    {
                        problems.Add(name);
                    }
                }
            }

            return (error, problems);
        }
        catch (JsonException)
        {
            return (null, []);
        }

        static bool IsKey(string value) => value.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.');
    }

    /// <summary>The outcome word of a 200 answer (<c>{"outcome": "...", "duplicate": false}</c>), or null.</summary>
    public static string? ReadOutcome(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 16 * 1024)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String ? outcome.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The UTF-8 text of <paramref name="body"/>, for tests that read what was sent.</summary>
    public static string Text(byte[] body) => Encoding.UTF8.GetString(body);
}

/// <summary>What <see cref="PushRelayClientRules.Prepare"/> made of a message: the five fields to send, or the word that the token itself is not valid.</summary>
public sealed record PushRelayPrepared(PushRelayMessage? Message)
{
    public static PushRelayPrepared TokenInvalid { get; } = new((PushRelayMessage?)null);

    public bool IsTokenInvalid => Message is null;
}
