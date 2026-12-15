using Erp.Kernel.Application.ControlPlane.PlatformConsole;

namespace Erp.Kernel.Application.ControlPlane.PushRelay;

/// <summary>
/// One signed request as the relay's endpoint hands it over: the four protocol headers as sent (unchecked), the raw body, and the caller's address and
/// correlation id for the platform audit. Nothing here names a customer: the relay finds the licence from the verified key (D-02, R-770 ruling 1).
/// </summary>
public sealed record PushRelayRequest(string Method, string Path, string? KeyId, string? Time, string? Nonce, string? Signature, byte[] Body, string? IpAddress, Guid? CorrelationId);

/// <summary>
/// The relay's answer: the HTTP status, the error key of a refusal (problem title) with the names of refused fields, <c>Retry-After</c> seconds, or the body
/// of a success. A refusal never carries a value from the request.
/// </summary>
public sealed record PushRelayAnswer(int Status, string? Error = null, object? Body = null, int? RetryAfterSeconds = null, IReadOnlyList<string>? Problems = null)
{
    public static PushRelayAnswer Refused(int status, string error, IReadOnlyList<string>? problems = null, int? retryAfter = null) => new(status, error, null, retryAfter, problems);
}

/// <summary>The answer of a send that reached the provider: its outcome (<see cref="PushRelayOutcomes"/>) and whether the id had already been answered.</summary>
public sealed record PushRelaySendResult(string Outcome, bool Duplicate);

/// <summary>The answer of a registration: the licence and key it registered, the licence's end date, and the key it replaced, if any.</summary>
public sealed record PushRelayRegistrationResult(string LicenceCode, string KeyId, int LicenceVersion, DateOnly? LicenceEndsOn, string? ReplacedKeyId, DateTimeOffset? ReplacedKeyRetiresAt);

/// <summary>Installation registration at licence refresh (slice S1.77a Build item 2): a licence and a signing key, proven by the key's own signature.</summary>
public interface IPushRelayRegistration
{
    Task<PushRelayAnswer> RegisterAsync(PushRelayRequest request, CancellationToken cancellationToken);
}

/// <summary>Delivery of one message for an on-premises installation (slice S1.77a Build item 1).</summary>
public interface IPushRelaySender
{
    Task<PushRelayAnswer> SendAsync(PushRelayRequest request, CancellationToken cancellationToken);
}

/// <summary>A licence on the console's relay page (Build item 3): facts, limits, block and today's counts; never a token, title or link.</summary>
public sealed record PushRelayLicenceRow(
    Guid Id,
    string LicenceCode,
    string Status,
    int LicenceVersion,
    bool MobileApps,
    DateOnly? LicenceEndsOn,
    DateTimeOffset LicenceCheckedAt,
    int? RatePerMinute,
    int? RatePerDay,
    int? LimitPerMinute,
    int? LimitPerDay,
    DateTimeOffset? BlockedAt,
    string? BlockedBy,
    string? BlockReason,
    int ActiveKeys,
    int SentToday,
    int RefusedToday,
    string? LastRefusalCode,
    DateTimeOffset? LastRefusalAt,
    DateTimeOffset? LastUsedAt);

/// <summary>A key of an installation: <c>active</c>, <c>retiring</c> (replaced, still in its overlap), <c>retired</c> or <c>revoked</c>; the fingerprint is the SHA-256 of the public key.</summary>
public sealed record PushRelayInstallationRow(Guid Id, string KeyId, string State, string Fingerprint, DateTimeOffset RegisteredAt, string? ReplacesKeyId, DateTimeOffset? RetiresAt,
    DateTimeOffset? RevokedAt, string? RevokedBy, string? RevokeReason, DateTimeOffset? LastUsedAt);

/// <summary>One day of a licence's counts (UTC days).</summary>
public sealed record PushRelayDayRow(DateOnly Day, int Sent, int Refused);

/// <summary>How many delivery records of the last days ended with each outcome.</summary>
public sealed record PushRelayOutcomeRow(string Outcome, int Count);

/// <summary>
/// A registration window (review S1.77 H1, R-779): while <c>open</c> one installation key of the licence may register with the licence alone; <c>used</c> names the
/// key that did, <c>closed</c> was closed on the console, <c>expired</c> ran out unused.
/// </summary>
public sealed record PushRelayWindowRow(Guid Id, string LicenceCode, string State, DateTimeOffset OpenedAt, DateTimeOffset ClosesAt, string? OpenedBy, string Reason,
    DateTimeOffset? UsedAt, string? UsedKeyId, DateTimeOffset? ClosedAt, string? ClosedBy);

/// <summary>A licence's page: the licence, its keys, the last 14 days and the outcomes of the last 7, the open unblock request, if any, and its registration windows.</summary>
public sealed record PushRelayLicenceDetail(PushRelayLicenceRow Licence, IReadOnlyList<PushRelayInstallationRow> Installations, IReadOnlyList<PushRelayDayRow> Days,
    IReadOnlyList<PushRelayOutcomeRow> Outcomes, Guid? OpenUnblockRequestId, IReadOnlyList<PushRelayWindowRow> Windows);

/// <summary>
/// The relay page: whether this installation runs the relay and has a provider, the relay's settings (null = not set, the relay then refuses), and the
/// licences that registered.
/// </summary>
public sealed record PushRelayOverview(bool Enabled, bool ProviderConfigured, int? RatePerMinute, int? RatePerDay, int? NonceWindowSeconds, int? DeliveryRetentionDays,
    IReadOnlyList<PushRelayLicenceRow> Licences, IReadOnlyList<PushRelayWindowRow> OpenWindows);

public sealed record PushRelayConsoleResult(bool Done, string? Error = null, bool NotFound = false, PushRelayLicenceDetail? Detail = null, Guid? RequestId = null,
    PushRelayWindowRow? Window = null)
{
    public static PushRelayConsoleResult Missing { get; } = new(false, NotFound: true);

    public static PushRelayConsoleResult Refused(string error) => new(false, error);
}

/// <summary>
/// The console's relay page (slice S1.77a Build item 3): licences using the relay, usage and refusals, block at once by one person, unblock only by a second
/// platform admin (a held request of kind <c>push_relay_unblock</c>), revoking an installation key, and limits raised on request (R-771). Every action writes
/// the platform audit. A key registers with the licence alone only through a registration window opened here (review S1.77 H1).
/// </summary>
public interface IPlatformPushRelay
{
    Task<PushRelayOverview> ListAsync(PlatformCaller caller, CancellationToken cancellationToken);

    Task<PushRelayLicenceDetail?> GetAsync(PlatformCaller caller, Guid licenceId, CancellationToken cancellationToken);

    Task<PushRelayConsoleResult> BlockAsync(PlatformCaller caller, Guid licenceId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PushRelayConsoleResult> AskUnblockAsync(PlatformCaller caller, Guid licenceId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PushRelayConsoleResult> RevokeKeyAsync(PlatformCaller caller, Guid installationId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    /// <summary>Opens a registration window for a licence code (1 to 72 hours, with a reason): the only way a key registers with the licence alone (review H1).</summary>
    Task<PushRelayConsoleResult> OpenWindowAsync(PlatformCaller caller, string? licenceCode, int? hours, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PushRelayConsoleResult> CloseWindowAsync(PlatformCaller caller, Guid windowId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PushRelayConsoleResult> SetLimitsAsync(PlatformCaller caller, Guid licenceId, int? perMinute, int? perDay, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>Error keys of the console's relay page.</summary>
public static class PushRelayConsoleErrors
{
    public const string NotBlocked = "errors.platform.push_relay.not_blocked";
    public const string AlreadyBlocked = "errors.platform.push_relay.already_blocked";
    public const string KeyAlreadyRevoked = "errors.platform.push_relay.key_already_revoked";
    public const string LimitInvalid = "errors.platform.push_relay.limit_invalid";
    public const string WindowInvalid = "errors.platform.push_relay.window_invalid";
    public const string WindowNotOpen = "errors.platform.push_relay.window_not_open";
}
