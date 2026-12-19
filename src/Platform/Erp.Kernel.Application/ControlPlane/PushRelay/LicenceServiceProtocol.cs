using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Erp.Kernel.Application.ControlPlane.PushRelay;

/// <summary>
/// The vendor's licence service (slice S1.74a2, FR-KRN-ENT-11, rulings R-1260 and R-1378): two signed requests an on-premises installation may send, each only
/// while the customer has consented to it (both off by default): <b>activation</b> ("licence id X at version N is installed here"; the answer is the newest file
/// the vendor issued to that customer, if newer) and the <b>usage report</b> (the month's usage counts only: no names, no personal data, no business data).
/// Both are signed by the installation key registered at the push relay, with the relay's headers and code (<see cref="PushRelayProtocol"/>), and answered on
/// the console host. This file is the pure part both sides share: paths, bodies (parsed strictly: an unknown field is refused, so nothing but counts can be
/// sent), errors and the installation's state words.
/// </summary>
public static class LicenceServiceProtocol
{
    public const string ActivationPath = "/api/licence-service/activation";
    public const string UsagePath = "/api/licence-service/usage";

    /// <summary>The counts a usage report may carry: exactly the meters of the usage statement (cp.usage_meters.meter_key).</summary>
    public static readonly IReadOnlyList<string> Meters = ["active_users", "active_employees", "companies", "storage_bytes", "api_calls"];

    /// <summary>The activation body: the licence id and version installed (the licence id may be absent for a file signed before S1.74a).</summary>
    public static byte[] ActivationBody(Guid? licenceId, int version) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["licence_id"] = licenceId?.ToString(), ["version"] = version }.ToJsonString());

    /// <summary>The usage report body: the month (yyyyMM) and its counts.</summary>
    public static byte[] UsageBody(string period, IReadOnlyDictionary<string, long> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        var readings = new JsonObject();
        foreach (var (meter, value) in counts.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            readings[meter] = value;
        }

        return Encoding.UTF8.GetBytes(new JsonObject { ["period"] = period, ["readings"] = readings }.ToJsonString());
    }

    /// <summary>An activation request read strictly; the error names the field, never its value.</summary>
    public static (ActivationRequest? Value, string? Error) ParseActivation(byte[] body)
    {
        if (Object(body) is not { } json || json.Any(p => p.Key is not ("licence_id" or "version")))
        {
            return (null, LicenceServiceErrors.BodyInvalid);
        }

        Guid? licenceId = null;
        if (json["licence_id"] is JsonValue id)
        {
            if (!id.TryGetValue<string>(out var text) || !Guid.TryParseExact(text, "D", out var parsed))
            {
                return (null, LicenceServiceErrors.BodyInvalid);
            }

            licenceId = parsed;
        }
        else if (json["licence_id"] is not null)
        {
            return (null, LicenceServiceErrors.BodyInvalid);
        }

        return json["version"] is JsonValue v && v.TryGetValue<int>(out var version) && version > 0
            ? (new ActivationRequest(licenceId, version), null)
            : (null, LicenceServiceErrors.BodyInvalid);
    }

    /// <summary>A usage report read strictly: the month and whole, non-negative counts of known meters, nothing else.</summary>
    public static (UsageReport? Value, string? Error) ParseUsage(byte[] body)
    {
        if (Object(body) is not { } json || json.Any(p => p.Key is not ("period" or "readings")))
        {
            return (null, LicenceServiceErrors.BodyInvalid);
        }

        if (json["period"] is not JsonValue p || !p.TryGetValue<string>(out var period) || !IsPeriod(period))
        {
            return (null, LicenceServiceErrors.BodyInvalid);
        }

        if (json["readings"] is not JsonObject readings || readings.Count == 0)
        {
            return (null, LicenceServiceErrors.BodyInvalid);
        }

        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var (meter, node) in readings)
        {
            if (!Meters.Contains(meter) || node is not JsonValue value || !value.TryGetValue<long>(out var count) || count < 0)
            {
                return (null, LicenceServiceErrors.BodyInvalid);
            }

            counts[meter] = count;
        }

        return (new UsageReport(period, counts), null);
    }

    /// <summary>A month as yyyyMM.</summary>
    public static bool IsPeriod(string? text) =>
        text is { Length: 6 } && DateTime.TryParseExact(text + "01", "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static JsonObject? Object(byte[] body)
    {
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What an installation says it has installed.</summary>
public sealed record ActivationRequest(Guid? LicenceId, int Version);

/// <summary>A month's counts (meter → count).</summary>
public sealed record UsageReport(string Period, IReadOnlyDictionary<string, long> Counts);

/// <summary>The activation answer: the newest file the vendor issued to the customer when it is newer than the one installed, else no file.</summary>
public sealed record ActivationAnswer(string? File, int? Version);

/// <summary>The usage answer: the month and how many counts were recorded.</summary>
public sealed record UsageAnswer(string Period, int Recorded);

/// <summary>Problem titles of the licence service (the relay's own titles answer a bad signature, a replay, a stale time or a revoked key).</summary>
public static class LicenceServiceErrors
{
    public const string NotConfigured = "errors.licence_service.not_configured";
    public const string BodyInvalid = "errors.licence_service.body_invalid";
    public const string LicenceUnknown = "errors.licence_service.licence_unknown";
    public const string CustomerUnknown = "errors.licence_service.customer_unknown";
}

/// <summary>
/// The customer settings of consent (R-1378): both off by default; switching one on waits for a second person (requires_approval), which records who asked and
/// who approved; switching one off is immediate (withdrawing consent never waits).
/// </summary>
public static class LicenceConsent
{
    public const string OnlineActivation = "cfg.licence.online_activation";
    public const string UsageReporting = "cfg.licence.usage_reporting";

    public static readonly IReadOnlySet<string> Keys = new HashSet<string>(StringComparer.Ordinal) { OnlineActivation, UsageReporting };

    /// <summary>True when the change only withdraws consent (sets false, or resets to the default, which is false): applied at once, never held.</summary>
    public static bool IsWithdrawal(string key, JsonElement? value) =>
        Keys.Contains(key) && (value is null || value.Value.ValueKind is JsonValueKind.False or JsonValueKind.Null);
}

/// <summary>The installation's state words of one online step, kept with the licence refresh's outcome and in the customer's security events.</summary>
public static class LicenceServiceStates
{
    public const string Off = "off";                     // no consent: nothing was sent
    public const string NotConfigured = "not_configured"; // consent given but the relay settings or key are missing: nothing was sent
    public const string NotRegistered = "not_registered"; // the installation key is not (yet) accepted by the vendor
    public const string Unreachable = "unreachable";
    public const string UpToDate = "up_to_date";          // activation: no newer file
    public const string Applied = "applied";              // activation: a newer file was taken
    public const string ApplyRefused = "apply_refused";   // activation: a newer file came but this installation refused it (kept, not applied)
    public const string Reported = "reported";            // usage: the vendor recorded the counts
    public const string Refused = "refused";              // the vendor refused the request (the problem title is kept)

    /// <summary>The state of an answer to a signed request.</summary>
    public static string Of(int status) => status switch
    {
        >= 200 and < 300 => Reported,
        401 => NotRegistered,
        503 => NotConfigured,
        _ => Refused,
    };
}

/// <summary>The vendor's side of the licence service (console host, endpoint kind <c>relay</c>).</summary>
public interface ILicenceServiceVendor
{
    Task<PushRelayAnswer> ActivateAsync(PushRelayRequest request, CancellationToken cancellationToken);

    Task<PushRelayAnswer> ReportUsageAsync(PushRelayRequest request, CancellationToken cancellationToken);
}
