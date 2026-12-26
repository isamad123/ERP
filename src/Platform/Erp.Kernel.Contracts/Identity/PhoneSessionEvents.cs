namespace Erp.Kernel.Contracts.Identity;

/// <summary>
/// The kernel's events after which a person's phone is no longer signed in (slice S1.81b, R-1946, additive), for a module that keeps something running for a phone and must end it. No event
/// holds the phone's installation identifier or a token.
/// </summary>
public static class PhoneSessionEvents
{
    /// <summary>Sign-in sessions of the user (the aggregate) ended: <c>session</c> with <c>device</c> (null for a browser's), or <c>count</c> without a session when all of them ended.</summary>
    public const string SessionsRevoked = "iam.sessions_revoked";

    /// <summary>The phone (the aggregate) was blocked.</summary>
    public const string DeviceBlocked = "iam.device.blocked";

    /// <summary>The phone (the aggregate) was revoked and told to wipe itself, also when its user leaves or is disabled.</summary>
    public const string DeviceRevoked = "iam.device.revoked";
}
