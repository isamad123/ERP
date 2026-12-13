namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>A support grant on the console (slice S1.63b, FR-ADM-PLT-09): whose, for which customer database, its areas, state and use.</summary>
public sealed record PlatformSupportGrantRow(
    Guid Id, string CustomerCode, string Code, string EnvType, Guid PlatformUserId, string VendorName, IReadOnlyList<string> Areas, string Reason, int DurationMinutes,
    DateTimeOffset RequestedAt, string Status, DateTimeOffset? DecidedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, DateTimeOffset? LastUsedAt);

/// <summary>What a support person asks for: the customer database (<c>production</c> by default, or <c>uat</c>/<c>sandbox</c>), areas, reason and minutes.</summary>
public sealed record PlatformSupportBody(string? Environment, IReadOnlyList<string>? Areas, string? Reason, int? DurationMinutes);

/// <summary>An opened grant: the read-only token for the customer's host (memory only) and when it ends.</summary>
public sealed record PlatformSupportToken(string Token, string Host, DateTimeOffset ExpiresAt);

/// <summary>The answer of a support action: done (with the grant or the token), not found, or refused with a key.</summary>
public sealed record PlatformSupportResult(bool Done, bool NotFound = false, string? Error = null, PlatformSupportGrantRow? Grant = null, PlatformSupportToken? Token = null);

/// <summary>
/// The vendor's side of support grants (slice S1.63b, Build item 10; FR-KRN-TEN-12, FR-ADM-PLT-09): ask a customer, open an approved grant for a time-boxed,
/// read-only token, withdraw it, list grants with their use. Approval is the customer's alone (in its own web application).
/// </summary>
public interface IPlatformSupport
{
    Task<IReadOnlyList<PlatformSupportGrantRow>> ListAsync(PlatformCaller caller, string? customerCode, CancellationToken cancellationToken);

    Task<PlatformSupportResult> RequestAsync(PlatformCaller caller, string customerCode, PlatformSupportBody body, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformSupportResult> OpenAsync(PlatformCaller caller, Guid grantId, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformSupportResult> WithdrawAsync(PlatformCaller caller, Guid grantId, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>Error keys of the console's support grants.</summary>
public static class PlatformSupportErrors
{
    public const string Invalid = "errors.platform.support.invalid";
    public const string TooLong = "errors.platform.support.too_long";
    public const string NotApproved = "errors.platform.support.not_approved";
    public const string NotYours = "errors.platform.support.not_yours";
    public const string State = "errors.platform.support.state";
    public const string Unreachable = "errors.platform.support.unreachable";
}
