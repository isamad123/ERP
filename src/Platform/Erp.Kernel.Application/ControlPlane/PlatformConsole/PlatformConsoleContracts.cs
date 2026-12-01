namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>Where a console request came from (slice S1.17a Build item 4): address, correlation id and browser; all optional.</summary>
public sealed record PlatformRequestInfo(string? IpAddress, Guid? CorrelationId, string? UserAgent)
{
    /// <summary>A command typed on the migrator host: no address, no correlation id.</summary>
    public static readonly PlatformRequestInfo CommandLine = new(null, null, "migrator");
}

/// <summary>The signed-in platform user of a console request, read again from the control plane on every request.</summary>
public sealed record PlatformCaller(Guid UserId, Guid SessionId, string Email, string DisplayName, string Role);

public enum PlatformAuthOutcome
{
    Failed,
    MfaRequired,
    Tokens,
    Invalid,
}

public sealed record PlatformTokenPair(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, Guid SessionId);

/// <summary>The answer of a platform sign-in step; only the fields of the outcome are set. Errors are localization keys.</summary>
public sealed record PlatformAuthResult(PlatformAuthOutcome Outcome, PlatformTokenPair? Tokens = null, string? ChallengeToken = null, IReadOnlyList<string>? Errors = null)
{
    public static readonly PlatformAuthResult Failed = new(PlatformAuthOutcome.Failed);
}

/// <summary>The authenticator to set up at activation: the secret as text and as an <c>otpauth://</c> link (shown as a QR code).</summary>
public sealed record PlatformEnrolment(Guid DeviceId, string Email, string DisplayName, string Secret, string Uri);

/// <summary>Error keys of the platform console (texts in the console's lazy catalogues and the server catalogues).</summary>
public static class PlatformErrors
{
    public const string SignInFailed = "errors.platform.sign_in_failed";
    public const string CodeInvalid = "errors.platform.code_invalid";
    public const string Forbidden = "errors.platform.forbidden";
    public const string NotFound = "errors.platform.not_found";
    public const string InvalidRequest = "errors.platform.invalid_request";
    public const string EmailTaken = "errors.platform.email_taken";
    public const string EmailInvalid = "errors.platform.email_invalid";
    public const string RoleInvalid = "errors.platform.role_invalid";
    public const string ReasonRequired = "errors.platform.reason_required";
    public const string LastAdmin = "errors.platform.last_admin";
    public const string Self = "errors.platform.not_on_yourself";
    public const string SessionEnded = "errors.platform.session_ended";
}

public sealed record PlatformUserRow(Guid Id, string Email, string DisplayName, string Role, string Status, bool Activated, bool Locked, DateTimeOffset? LastSignInAt, DateTimeOffset CreatedAt);

/// <summary>An activation link's token and end; the endpoint turns it into a link on the platform host it was asked on.</summary>
public sealed record PlatformActivation(Guid UserId, string Token, DateTimeOffset ExpiresAt);

/// <summary>The outcome of an administrator's action: done, a refusal with its key, or not found.</summary>
public sealed record PlatformAdminResult(bool Done, string? Error = null, bool NotFound = false, PlatformActivation? Activation = null, PlatformUserRow? User = null)
{
    public static PlatformAdminResult Refused(string error) => new(false, error);

    public static readonly PlatformAdminResult Missing = new(false, NotFound: true);
}

public sealed record PlatformAuditRow(Guid Id, DateTimeOffset OccurredAt, Guid? PlatformUserId, string? Email, string Action, string? Outcome, string? TenantCode, string? IpAddress, Guid? CorrelationId, string Details);

public sealed record PlatformAuditQuery(DateTimeOffset? From, DateTimeOffset? To, Guid? PlatformUserId, string? Action, string? Outcome, string? TenantCode, DateTimeOffset? Before, Guid? BeforeId, int Limit);

public sealed record PlatformAuditPage(IReadOnlyList<PlatformAuditRow> Rows, bool More);

/// <summary>Sign-in of vendor staff (slice S1.17a); implemented over the control plane in the kernel's infrastructure.</summary>
public interface IPlatformSignIn
{
    Task<PlatformAuthResult> SignInAsync(string? email, string? password, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAuthResult> CompleteMfaAsync(string? challengeToken, string? code, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformEnrolment?> StartActivationAsync(string? activationToken, CancellationToken cancellationToken);

    Task<PlatformAuthResult> CompleteActivationAsync(string? activationToken, string? newPassword, Guid deviceId, string? code, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAuthResult> RefreshAsync(string? refreshToken, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task SignOutAsync(Guid userId, Guid sessionId, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformCaller?> CheckSessionAsync(Guid userId, Guid sessionId, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>Platform users, roles and the platform audit (slice S1.17a).</summary>
public interface IPlatformUsers
{
    Task<IReadOnlyList<PlatformUserRow>> ListAsync(PlatformCaller caller, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAdminResult> CreateAsync(PlatformCaller caller, string? email, string? displayName, string? role, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAdminResult> ChangeRoleAsync(PlatformCaller caller, Guid userId, string? role, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAdminResult> ChangeStatusAsync(PlatformCaller caller, Guid userId, string? status, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAdminResult> ResetSignInAsync(PlatformCaller caller, Guid userId, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAdminResult> NewActivationLinkAsync(PlatformCaller caller, Guid userId, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task<PlatformAuditPage> AuditAsync(PlatformCaller caller, PlatformAuditQuery query, PlatformRequestInfo request, CancellationToken cancellationToken);

    Task RecordRefusalAsync(PlatformCaller caller, string action, string permission, PlatformRequestInfo request, CancellationToken cancellationToken);
}

/// <summary>Claim names of platform access tokens (slice S1.17a).</summary>
public static class PlatformClaims
{
    /// <summary>Set to <c>1</c> on every platform token; customer tokens never carry it.</summary>
    public const string Platform = "platform";
}
