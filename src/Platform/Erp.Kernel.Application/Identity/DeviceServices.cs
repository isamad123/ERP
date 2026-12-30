namespace Erp.Kernel.Application.Identity;

/// <summary>
/// What the app says about its phone at sign-in and refresh (slice S1.61a Build items 1 to 3; FR-HRM-MOB-24): the installation identifier (hashed by the
/// server, never stored, logged or answered), platform, versions, the model and the risk signals (named booleans; recorded, never trusted alone), and the
/// phone's clock (SYN-10). No hardware serial is asked for.
/// </summary>
public sealed record MobileDeviceInfo(
    string? InstallId,
    string? Platform,
    string? AppVersion,
    string? OsVersion = null,
    string? Model = null,
    IReadOnlyDictionary<string, bool>? RiskSignals = null,
    DateTimeOffset? DeviceTime = null);

/// <summary>Localization keys of the refusals of a phone (slice S1.61a); the endpoints answer them as problem titles.</summary>
public static class DeviceRefusals
{
    public const string Invalid = "errors.iam.device.invalid";
    public const string LimitNotSet = "errors.iam.device.limit_not_set";
    public const string LimitReached = "errors.iam.device.limit_reached";
    public const string Blocked = "errors.iam.device.blocked";
    public const string WipeRequired = "errors.iam.device.wipe_required";
    public const string Revoked = "errors.iam.device.revoked";
    public const string UpdateRequired = "errors.iam.device.update_required";
    public const string RiskBlocked = "errors.iam.device.risk_blocked";
    public const string NotLicensed = "errors.iam.device.not_licensed";
    public const string NotAllowed = "errors.iam.device.not_allowed";
    public const string RequestOutdated = "errors.iam.device.request_outdated";
    public const string OwnDevice = "errors.iam.device.own_device";
    public const string ReasonRequired = "errors.iam.device.reason_required";
    public const string SessionEnded = "errors.iam.session.ended";
    public const string StepUpNotMobile = "errors.iam.step_up.not_mobile";
}

/// <summary>A registered phone as the person or an administrator sees it. The installation identifier and its hash are never part of it.</summary>
public sealed record DeviceView(
    Guid Id,
    Guid UserId,
    string? UserName,
    string Platform,
    string AppVersion,
    string? OsVersion,
    string? Model,
    string? Label,
    string TrustState,
    IReadOnlyList<string> RiskSignals,
    DateTimeOffset? RiskFlaggedAt,
    DateTimeOffset RegisteredAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset? LastSyncAt,
    int? ClockSkewSeconds,
    DateTimeOffset? TrustDecidedAt,
    DateTimeOffset? RevokedAt,
    string? RevokedReason,
    DateTimeOffset? WipeRequestedAt,
    DateTimeOffset? WipeConfirmedAt,
    bool IsCurrent,
    Guid? PendingTrustRequestId);

/// <summary>A page of phones; <see cref="Next"/> is passed back as <c>after</c>.</summary>
public sealed record DevicePage(IReadOnlyList<DeviceView> Items, Guid? Next);

/// <summary>Filters of the administrators' list of phones.</summary>
public sealed record DeviceFilter(Guid? UserId, string? TrustState, bool? Flagged, bool? WipeUnconfirmed, Guid? After, int Limit);

/// <summary>The outcome of an administrator's decision on a phone.</summary>
public sealed record DeviceDecision(bool Done, Guid? PendingRequestId)
{
    public static DeviceDecision Applied { get; } = new(true, null);
}

/// <summary>A refusal of a device action: 404 (<see cref="NotFound"/>), 403, or 400 with a localization key.</summary>
public sealed class DeviceRequestException(int status, string errorKey) : Exception(errorKey)
{
    public const string NotFound = "errors.data.not_found";

    public int Status { get; } = status;

    public string ErrorKey { get; } = errorKey;
}

/// <summary>The answer of a step-up: until when the listed actions are allowed on this session.</summary>
public sealed record StepUpResult(DateTimeOffset Until, IReadOnlyList<string> Actions);

/// <summary>
/// The device registry (slice S1.61a Build items 1, 2 and 4; FR-KRN-SYN-01, SYN-12, FR-HRM-MOB-24, MOB-25, MOB-28, MSEC-04, MSEC-13): a person's own phones and
/// the administrators' list, trust, block and revoke. Revoking ends the phone's sessions and sends the wipe command; every change is a security event.
/// Registration itself is part of the mobile sign-in (<see cref="IAuthenticationService.SignInAsync"/> with <see cref="ClientInfo.Device"/>).
/// </summary>
public interface IDeviceService
{
    Task<IReadOnlyList<DeviceView>> ListMineAsync(Guid userId, Guid? currentDeviceId, CancellationToken cancellationToken);

    /// <summary>The person revokes one of their own phones (a lost phone): its sessions end and the wipe command is sent. False when it is not theirs.</summary>
    Task<bool> RevokeMineAsync(Guid userId, Guid deviceId, string? reason, CancellationToken cancellationToken);

    Task<DevicePage> ListAsync(DeviceFilter filter, CancellationToken cancellationToken);

    Task<DeviceView> GetAsync(Guid deviceId, CancellationToken cancellationToken);

    /// <summary>Trusts a pending or blocked phone; held for a second person while <c>iam.device.trust_needs_second_person</c> is on. Never one's own phone.</summary>
    Task<DeviceDecision> TrustAsync(Guid deviceId, string? reason, CancellationToken cancellationToken);

    /// <summary>Blocks a phone: its sessions end; it can be trusted again later.</summary>
    Task<DeviceDecision> BlockAsync(Guid deviceId, string? reason, CancellationToken cancellationToken);

    /// <summary>Revokes a phone for good: its sessions end and the wipe command is sent.</summary>
    Task<DeviceDecision> RevokeAsync(Guid deviceId, string? reason, CancellationToken cancellationToken);
}

/// <summary>
/// What the app reads at start (slice S1.61a Build item 5; FR-KRN-SYN-09, FR-KRN-INT-11, FR-HRM-MOB-07, MOB-08, OFF-08, OFF-11): versions and update mode,
/// offline limits, session and lock times, biometric unlock rule, step-up actions and the licensed features. Sync limits join it with the sync endpoints (S1.61b).
/// </summary>
public sealed record MobilePolicy(
    string Platform,
    string? MinVersion,
    string? CurrentVersion,
    string UpdateMode,
    string Update,
    int? MaxOfflineHours,
    int BackdatingHours,
    int SessionIdleMinutes,
    int SessionAbsoluteMinutes,
    int InactivityLockMinutes,
    string BiometricUnlock,
    IReadOnlyList<string> StepUpActions,
    int StepUpMinutes,
    string? DeviceTrust,
    IReadOnlyList<string> TrustedFunctions,
    bool TrustRequired,
    IReadOnlyList<string> Features,
    DateTimeOffset ServerTime,
    MobileSyncLimits? Sync = null,
    IReadOnlyList<string>? WidgetOrder = null,
    IReadOnlyList<string>? HiddenWidgets = null);

/// <summary>
/// The sync limits of the app (slice S1.61b; FR-KRN-SYN-11, FR-HRM-OFF-08): rows per page, oldest token, upload piece size and what an action older than the
/// backdating window meets. The API versions served are in every answer's <c>Api-Supported-Versions</c> header (S1.53b).
/// </summary>
public sealed record MobileSyncLimits(int PageSize, int MaxAgeDays, int UploadChunkBytes, string BackdatingAction);

public interface IMobilePolicyService
{
    /// <summary>The policy for the signed-in person; <paramref name="deviceId"/> is the phone of a device-bound session (its version decides <c>Update</c>).</summary>
    Task<MobilePolicy> GetAsync(Guid userId, Guid? deviceId, CancellationToken cancellationToken);
}

/// <summary>The outcome of the per-request check of a device-bound session.</summary>
public enum DeviceRequestOutcome
{
    Allowed,

    /// <summary>401: the session ended, or the phone is not the session's.</summary>
    SessionEnded,

    /// <summary>401: the phone was revoked; the app erases its data and confirms.</summary>
    WipeRequired,

    /// <summary>403: the phone is blocked.</summary>
    Blocked,

    /// <summary>426: the app is below the lowest allowed version.</summary>
    UpdateRequired,

    /// <summary>403: the customer's licence no longer has the mobile apps.</summary>
    NotLicensed,
}

/// <summary>The per-request check's answer; <see cref="TrustState"/> and <see cref="StepUpAt"/> serve the device gate of the same request.</summary>
public sealed record DeviceRequestCheck(DeviceRequestOutcome Outcome, string? TrustState = null, DateTimeOffset? StepUpAt = null, string? MinVersion = null);

/// <summary>
/// Every request of a device-bound session is checked against the registry, not only at sign-in (slice S1.61a rules: "revoked or blocked devices refused on
/// every request"; FR-HRM-MSEC-08): the session is live and the phone's own, the phone is not revoked or blocked, its app is not below the lowest version,
/// and the customer is still licensed for the mobile apps.
/// </summary>
public interface IDeviceRequestChecker
{
    Task<DeviceRequestCheck> CheckAsync(Guid userId, Guid sessionId, Guid deviceId, CancellationToken cancellationToken);
}

/// <summary>
/// Every request of a signed-in person without a phone's session (a browser) is refused once the last day of the account is over (S1.94b, R-3110), once the account is locked, disabled or
/// archived, and once its session was ended, on every host at its next request (slice X2, R-3342); a phone's request asks it in <see cref="IDeviceRequestChecker"/>.
/// </summary>
public interface IAccountRequestChecker
{
    Task<bool> HasEndedAsync(Guid userId, Guid? sessionId, CancellationToken cancellationToken);
}

/// <summary>The signed-in request's device-bound session, set by the per-request check (scoped); empty for a browser session.</summary>
public sealed class CurrentDeviceSession
{
    public Guid? SessionId { get; private set; }

    public Guid? DeviceId { get; private set; }

    public Guid? UserId { get; private set; }

    public string? TrustState { get; private set; }

    public DateTimeOffset? StepUpAt { get; private set; }

    public bool IsDeviceSession => DeviceId is not null;

    public void Bind(Guid userId, Guid sessionId, Guid deviceId, string trustState, DateTimeOffset? stepUpAt)
    {
        UserId = userId;
        SessionId = sessionId;
        DeviceId = deviceId;
        TrustState = trustState;
        StepUpAt = stepUpAt;
    }
}

/// <summary>
/// Records in the customer's security events that one caller address reached the limit of a sign-in step (slice S1.76b, review L2): the step, the limit and the address, once per address,
/// step and minute. Sign-in failures have their own events; the other steps and the refused requests have only this one.
/// </summary>
public interface ISignInLimitLog
{
    Task RecordAsync(string signInStep, int limit, string? address, CancellationToken cancellationToken);
}

/// <summary>
/// The phones and browsers a person has signed in from before (slice S1.76b, R-2321, product owner 2026-12-26: "Let known devices through"). They may still try to sign in while their address
/// is stopped (R-1801), against a count of their own. The proof is something only that device holds: a phone's random installation identifier, whose hash the registry keeps, or a browser's
/// sealed mark, which nobody can make without the customer's key. A proof is worth something only for the account it was earned with, and it opens nothing: password, second factor and the
/// lockout of the account stay exactly as they are.
/// </summary>
public interface IKnownDevices
{
    /// <summary>
    /// The person whose device this provably is, or null. With <paramref name="login"/> only when it is that person's own user name or e-mail; a proof of somebody else's account answers like
    /// no proof at all. A browser's mark ends with a new password, with "sign out everywhere", with a disabled user and when its session was ended as not wanted; an ordinary sign-out keeps it.
    /// </summary>
    Task<Guid?> OwnerAsync(string? browserMark, string? installId, string? login, CancellationToken cancellationToken);

    /// <summary>The browser's mark after a completed sign-in: this session first, then those of other people the earlier mark named (a shared computer).</summary>
    Task<string?> MarkAsync(string? earlierMark, Guid sessionId, CancellationToken cancellationToken);
}
