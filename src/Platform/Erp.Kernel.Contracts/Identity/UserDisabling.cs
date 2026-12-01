namespace Erp.Kernel.Contracts.Identity;

/// <summary>What disabling a user came to.</summary>
public enum UserDisableOutcome
{
    /// <summary>The user is now disabled and their sessions ended.</summary>
    Disabled,

    /// <summary>The user was already disabled or archived.</summary>
    AlreadyDisabled,

    /// <summary>There is no such user.</summary>
    NotFound,

    /// <summary>The user cannot be disabled (their status does not allow it, or they are the last tenant administrator).</summary>
    NotAllowed,
}

/// <summary>
/// Disables a user from another module's code (slice S1.25b, CR-081 S1.25b detail; FR-HRM-EMP-17: the user linked to an employment is disabled when it ends). It does what the user
/// console's status change does: the status moves to disabled, every session and remembered browser ends, the status-changed event is raised and the last tenant administrator is never
/// disabled. The caller has decided the reason; it is recorded in the event. In-process, takes no permission: the calling module checks its own rules first.
/// </summary>
public interface IUserDisabling
{
    Task<UserDisableOutcome> DisableAsync(Guid userId, string reason, CancellationToken cancellationToken);
}
