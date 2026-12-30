namespace Erp.Kernel.Application.ControlPlane.PlatformConsole;

/// <summary>Where a console request came from (slice S1.17a Build item 4): address, correlation id and browser; all optional.</summary>
public sealed record PlatformRequestInfo(string? IpAddress, Guid? CorrelationId, string? UserAgent, string? ConsoleHost = null)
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
    /// <summary>G31: a test copy is being made or retired at this moment.</summary>
    public const string EnvironmentBusy = "errors.platform.environment.busy";
    public const string SignInFailed = "errors.platform.sign_in_failed";
    public const string CodeInvalid = "errors.platform.code_invalid";
    public const string Forbidden = "errors.platform.forbidden";
    public const string NotFound = "errors.platform.not_found";
    public const string InvalidRequest = "errors.platform.invalid_request";
    public const string EmailTaken = "errors.platform.email_taken";
    public const string EmailInvalid = "errors.platform.email_invalid";
    public const string RoleInvalid = "errors.platform.role_invalid";
    public const string ReasonRequired = "errors.platform.reason_required";

    /// <summary>Review G31 M2: a new link from this colleague would leave nobody who may approve what the colleague asks for; the link comes from the server.</summary>
    public const string LinkOnServer = "errors.platform.link_on_server";
    public const string LastAdmin = "errors.platform.last_admin";
    public const string Self = "errors.platform.not_on_yourself";
    public const string SessionEnded = "errors.platform.session_ended";
    public const string TenantUnknown = "errors.platform.tenant_unknown";
    public const string TenantState = "errors.platform.tenant_state";
    public const string BackupNotConfigured = "errors.platform.backup_not_configured";
    public const string BackupBusy = "errors.platform.operation_running";
    public const string EntitlementInvalid = "errors.platform.entitlement_invalid";
    public const string EntitlementMismatch = "errors.platform.entitlement_mismatch";
    public const string ProvisioningInvalid = "errors.platform.provisioning_invalid";
    public const string ViewInvalid = "errors.platform.view_invalid";
}

/// <summary>A person of the console. <c>LinkOnServer</c>: the reader may not send this person a new activation link (<see cref="PlatformErrors.LinkOnServer"/>).</summary>
public sealed record PlatformUserRow(Guid Id, string Email, string DisplayName, string Role, string Status, bool Activated, bool Locked, DateTimeOffset? LastSignInAt, DateTimeOffset CreatedAt,
    bool LinkOnServer = false);

/// <summary>An activation link's token and end; the endpoint turns it into a link on the platform host it was asked on.</summary>
public sealed record PlatformActivation(Guid UserId, string Token, DateTimeOffset ExpiresAt);

/// <summary>
/// The outcome of an administrator's action: done, a refusal with its key, or not found. <c>Activation</c> is for the service's own use
/// (it is e-mailed to the person and cleared before the answer leaves; S1.17b, review finding 4): <c>LinkSent</c> says whether the e-mail
/// went out. <c>RequestId</c> is set when the action waits for a second admin's approval.
/// </summary>
public sealed record PlatformAdminResult(bool Done, string? Error = null, bool NotFound = false, PlatformActivation? Activation = null, PlatformUserRow? User = null,
    Guid? RequestId = null, bool? LinkSent = null)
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

    /// <summary>
    /// Carries out a request a second admin approved (S1.17b): runs as the person who asked (they are the maker; the approver is in the
    /// request and the audit). Only the held kinds <c>platform_user_create</c>, <c>platform_user_reset</c> and <c>platform_user_role</c>.
    /// </summary>
    Task<PlatformAdminResult> ApplyApprovedAsync(Guid requestedBy, string kind, System.Text.Json.JsonElement payload, Guid requestId, PlatformRequestInfo request, CancellationToken cancellationToken);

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


/// <summary>Sends the activation link of a platform user to that person's own e-mail address through the operator relay (S1.17b, review finding 4).</summary>
public interface IPlatformMailer
{
    /// <summary>True when the relay accepted the message; false when no relay is set up or it refused (the person is told "link not sent"; an admin sends again).</summary>
    Task<bool> SendActivationAsync(string email, string displayName, string url, DateTimeOffset expiresAt, bool reset, CancellationToken cancellationToken);

    /// <summary>The same for a customer's first administrator after provisioning (the link points at the customer's own host; no vendor staff member sees it).</summary>
    Task<bool> SendCustomerAdminInvitationAsync(string email, string displayName, string customerName, string url, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>
    /// A notice to the platform's on-call address (slice S1.63a, R-678): a tenant a fleet run put into maintenance, a stopped run, a failed rollback.
    /// Plain English text written by the caller from codes only; never a customer value or a secret.
    /// </summary>
    Task<bool> SendOnCallAsync(string email, string subject, string text, CancellationToken cancellationToken);

    /// <summary>To the customer's contact (slice G19, R-3372), in English and Urdu: the customer is closed, their administrator can still take the copy of all data, and nothing is deleted before this day.</summary>
    Task<bool> SendClosingNoticeAsync(string email, string contactName, string customerName, DateOnly notBefore, CancellationToken cancellationToken);

    /// <summary>To the customer's contact (slice G19, R-3379), in English and Urdu: the data was deleted; the signed certificate stands in the message.</summary>
    Task<bool> SendDeletionCertificateAsync(string email, string contactName, string customerName, string number, DateTimeOffset deletedAt, DateOnly? outsideCopiesUntil, string certificateFile, CancellationToken cancellationToken);
}
