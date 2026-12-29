using System.Globalization;

namespace Erp.Kernel.Domain.Identity;

/// <summary>Trust states of a registered phone (slice S1.61a; FR-KRN-SYN-12, FR-HRM-MOB-25). <c>revoked</c> is final.</summary>
public static class DeviceTrustStates
{
    public const string Pending = "pending";
    public const string Trusted = "trusted";
    public const string Blocked = "blocked";
    public const string Revoked = "revoked";

    public static IReadOnlyList<string> All { get; } = [Pending, Trusted, Blocked, Revoked];
}

/// <summary>Platforms of the mobile app; Android only in Release 1.1 (R-622).</summary>
public static class DevicePlatforms
{
    public const string Android = "android";

    public static IReadOnlyList<string> All { get; } = [Android];
}

/// <summary>The risk signals the app may report (FR-HRM-MSEC-05, MSEC-06): named booleans, recorded and never trusted alone.</summary>
public static class DeviceRiskSignals
{
    public const string Rooted = "rooted";
    public const string Emulator = "emulator";
    public const string MockLocationSeen = "mock_location_seen";

    public static IReadOnlyList<string> All { get; } = [Rooted, Emulator, MockLocationSeen];
}

/// <summary>What a setting says to do with a reported risk signal (<c>iam.device.compromised_action</c>, <c>iam.device.mock_location_action</c>).</summary>
public static class DeviceRiskActions
{
    public const string Block = "block";
    public const string Flag = "flag";
    public const string Allow = "allow";
}

/// <summary>The outcome of the reported risk signals under the customer's settings.</summary>
public enum RiskOutcome
{
    /// <summary>Nothing reported, or the settings allow what was reported.</summary>
    Allow,

    /// <summary>Let in, and mark the phone for an administrator's review.</summary>
    Flag,

    /// <summary>Refused while the app reports the signal (the phone's trust is not changed).</summary>
    Block,
}

/// <summary>Why a phone may not be registered.</summary>
public enum RegistrationRefusal
{
    None,

    /// <summary><c>iam.device.max_per_user</c> is not set (0): no number is filled in for the customer (open point 1).</summary>
    LimitNotSet,

    /// <summary>The person already has as many live (not revoked) phones as the limit allows.</summary>
    LimitReached,
}

/// <summary>What the app should do about its version (FR-KRN-SYN-09, FR-HRM-MOB-08).</summary>
public static class UpdateAdvice
{
    /// <summary>The app is current (or no current version is set).</summary>
    public const string None = "none";

    /// <summary>A newer version exists; the app suggests it.</summary>
    public const string Prompt = "prompt";

    /// <summary>A newer version exists; the app waits until it is installed (the server still serves it).</summary>
    public const string Force = "force";

    /// <summary>Below the lowest allowed version: the server refuses the app.</summary>
    public const string Refused = "refused";
}

/// <summary>
/// A version of the app, <c>major.minor.patch</c> (each 0 to 9999). Compared number by number, so 1.10.0 is newer than 1.9.0.
/// </summary>
public readonly record struct AppVersion(int Major, int Minor, int Patch) : IComparable<AppVersion>
{
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 20)
        {
            return false;
        }

        var parts = text.Trim().Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (parts[i].Length is 0 or > 4 || !parts[i].All(char.IsAsciiDigit) || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i]))
            {
                return false;
            }
        }

        version = new AppVersion(numbers[0], numbers[1], numbers[2]);
        return true;
    }

    public int CompareTo(AppVersion other) =>
        Major != other.Major ? Major.CompareTo(other.Major) : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);

    public static bool operator <(AppVersion left, AppVersion right) => left.CompareTo(right) < 0;

    public static bool operator >(AppVersion left, AppVersion right) => left.CompareTo(right) > 0;

    public static bool operator <=(AppVersion left, AppVersion right) => left.CompareTo(right) <= 0;

    public static bool operator >=(AppVersion left, AppVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");
}

/// <summary>
/// The pure rules of the device registry, trust and device-bound sessions (slice S1.61a Build items 1 to 5; FR-KRN-SYN-01, SYN-09, SYN-12, IAM-19,
/// FR-HRM-MOB-24 to MOB-28, MSEC-05, MSEC-14). No number of its own: limits, windows and actions are the customer's settings.
/// </summary>
public static class DeviceRules
{
    public const int MaxTextLength = 100;
    public const int MaxOsVersionLength = 40;
    public const int MinInstallIdLength = 16;
    public const int MaxInstallIdLength = 200;

    /// <summary>
    /// A phone may be registered when the limit is set and the person's live phones (not revoked) are fewer than it. Re-signing in on an
    /// already registered phone is not a registration and is never refused by the limit.
    /// </summary>
    public static RegistrationRefusal CanRegister(int livePhones, int limit) =>
        limit <= 0 ? RegistrationRefusal.LimitNotSet : livePhones >= limit ? RegistrationRefusal.LimitReached : RegistrationRefusal.None;

    /// <summary>The trust a newly registered phone starts with: <c>trusted</c> after a full sign-in when the customer allows it, else <c>pending</c>.</summary>
    public static string InitialTrust(string? newDeviceSetting) =>
        newDeviceSetting == "trusted" ? DeviceTrustStates.Trusted : DeviceTrustStates.Pending;

    /// <summary>
    /// Only the known signals, only booleans, and only the ones reported true are kept (an unknown key or a non-boolean is dropped, never trusted).
    /// </summary>
    public static IReadOnlyDictionary<string, bool> NormalizeSignals(IReadOnlyDictionary<string, bool>? reported)
    {
        var kept = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        if (reported is null)
        {
            return kept;
        }

        foreach (var signal in DeviceRiskSignals.All)
        {
            if (reported.TryGetValue(signal, out var value) && value)
            {
                kept[signal] = true;
            }
        }

        return kept;
    }

    /// <summary>
    /// The decision table of risk signals (MSEC-05, MSEC-06): rooted and emulator follow <paramref name="compromisedAction"/>, a mock location
    /// follows <paramref name="mockLocationAction"/>; the strictest outcome of the reported signals wins. An unknown action counts as <c>flag</c>
    /// (a bad stored value never opens more than the shipped default).
    /// </summary>
    public static RiskOutcome DecideRisk(IReadOnlyDictionary<string, bool> signals, string? compromisedAction, string? mockLocationAction)
    {
        ArgumentNullException.ThrowIfNull(signals);
        var outcome = RiskOutcome.Allow;
        if (signals.GetValueOrDefault(DeviceRiskSignals.Rooted) || signals.GetValueOrDefault(DeviceRiskSignals.Emulator))
        {
            outcome = Stricter(outcome, Outcome(compromisedAction));
        }

        if (signals.GetValueOrDefault(DeviceRiskSignals.MockLocationSeen))
        {
            outcome = Stricter(outcome, Outcome(mockLocationAction));
        }

        return outcome;
    }

    /// <summary>
    /// The app's version against the customer's lowest and current versions (SYN-09, MOB-08). An empty or unreadable lowest version means no
    /// minimum; an unreadable app version is refused when a minimum is set (the server never guesses a version).
    /// </summary>
    public static string Advice(string? appVersion, string? minimum, string? current, string? updateMode)
    {
        var hasApp = AppVersion.TryParse(appVersion, out var app);
        if (AppVersion.TryParse(minimum, out var min) && (!hasApp || app < min))
        {
            return UpdateAdvice.Refused;
        }

        if (hasApp && AppVersion.TryParse(current, out var newest) && app < newest)
        {
            return updateMode == UpdateAdvice.Force ? UpdateAdvice.Force : UpdateAdvice.Prompt;
        }

        return UpdateAdvice.None;
    }

    /// <summary>Device time minus server time in whole seconds (SYN-10); null when the app sent no device time. Server time is authoritative.</summary>
    public static int? ClockSkewSeconds(DateTimeOffset? deviceTime, DateTimeOffset serverNow)
    {
        if (deviceTime is not { } device)
        {
            return null;
        }

        var seconds = (device - serverNow).TotalSeconds;
        return (int)Math.Clamp(Math.Round(seconds, MidpointRounding.AwayFromZero), int.MinValue, int.MaxValue);
    }

    /// <summary>A step-up made at <paramref name="stepUpAt"/> still elevates the listed actions at <paramref name="now"/>.</summary>
    public static bool StepUpFresh(DateTimeOffset? stepUpAt, DateTimeOffset now, int minutes) =>
        stepUpAt is { } at && minutes > 0 && at <= now && now - at < TimeSpan.FromMinutes(minutes);

    /// <summary>A trust state whose phone may hold a session (pending may, with the functions that need trust refused).</summary>
    public static bool MaySignIn(string trustState) => trustState is DeviceTrustStates.Trusted or DeviceTrustStates.Pending;

    /// <summary>An administrator may trust a pending or blocked phone; a revoked one is final.</summary>
    public static bool MayTrust(string trustState) => trustState is DeviceTrustStates.Pending or DeviceTrustStates.Blocked;

    /// <summary>An administrator may block a pending or trusted phone.</summary>
    public static bool MayBlock(string trustState) => trustState is DeviceTrustStates.Pending or DeviceTrustStates.Trusted;

    /// <summary>Every phone but a revoked one may be revoked.</summary>
    public static bool MayRevoke(string trustState) => trustState != DeviceTrustStates.Revoked;

    /// <summary>
    /// The gate of a function on a device-bound session (MOB-25, MSEC-09, IAM-19): a function listed in <c>iam.device.trusted_functions</c>
    /// needs a trusted phone when <c>iam.device.trust_required</c> applies to the person; an action listed in <c>iam.step_up.actions</c> needs a
    /// fresh step-up. A browser session is not a device session and is never refused here (Release 1.0 web behaviour unchanged).
    /// </summary>
    public static DeviceGateOutcome Gate(bool deviceSession, string? trustState, bool functionNeedsTrust, bool trustRequiredForPerson, bool functionNeedsStepUp, bool stepUpFresh)
    {
        if (!deviceSession)
        {
            return DeviceGateOutcome.Allowed;
        }

        if (functionNeedsTrust && trustRequiredForPerson && trustState != DeviceTrustStates.Trusted)
        {
            return DeviceGateOutcome.NotTrusted;
        }

        return functionNeedsStepUp && !stepUpFresh ? DeviceGateOutcome.StepUpRequired : DeviceGateOutcome.Allowed;
    }

    /// <summary>Trims and cuts a text the app reports; null when empty.</summary>
    public static string? Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        return trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    /// <summary>An installation identifier the app may send: 16 to 200 visible ASCII characters (it is hashed, never stored).</summary>
    public static bool ValidInstallId(string? installId) =>
        installId is { Length: >= MinInstallIdLength and <= MaxInstallIdLength } && installId.All(c => c is > ' ' and < (char)127);

    private static RiskOutcome Outcome(string? action) => action switch
    {
        DeviceRiskActions.Block => RiskOutcome.Block,
        DeviceRiskActions.Allow => RiskOutcome.Allow,
        _ => RiskOutcome.Flag,
    };

    private static RiskOutcome Stricter(RiskOutcome a, RiskOutcome b) => (RiskOutcome)Math.Max((int)a, (int)b);
}

/// <summary>The answer of the device gate for one function.</summary>
public enum DeviceGateOutcome
{
    Allowed,
    NotTrusted,
    StepUpRequired,
}
