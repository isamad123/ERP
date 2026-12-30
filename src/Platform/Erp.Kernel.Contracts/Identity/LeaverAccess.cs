namespace Erp.Kernel.Contracts.Identity;

/// <summary>What limiting the sign-in of somebody who left came to.</summary>
public enum LeaverAccessOutcome
{
    /// <summary>The sign-in now reaches only what is open to leavers, until the day; every earlier session, remembered browser and phone ended.</summary>
    Limited,

    /// <summary>It was limited before; a later day than the one it had now counts.</summary>
    AlreadyLimited,

    /// <summary>Nothing to limit: the day is over already, or the person never used the account. The caller disables it, as without a limited access.</summary>
    NotOpen,

    /// <summary>The user was already disabled or archived.</summary>
    AlreadyDisabled,

    /// <summary>There is no such user.</summary>
    NotFound,

    /// <summary>They are the last tenant administrator.</summary>
    NotAllowed,
}

/// <summary>A leaver's sign-in now: until which day it is open, and whether it still is.</summary>
public sealed record LeaverAccessState(DateOnly? Until, bool Open);

/// <summary>
/// The sign-in of a person who left, limited to what is open to leavers (gap part G24, R-3861; the opposite of a role: whatever roles the account keeps, only the addresses marked for leavers answer and
/// only the permissions the modules named for them (<see cref="Access.LeaverPermissions"/>) count, over the person's own records). It ends by itself after the day, as every account with a last day does;
/// ending it at once is <see cref="IUserDisabling"/>. In-process, takes no permission: the calling module checks its own rules first.
/// </summary>
public interface ILeaverAccess
{
    /// <summary>Limits the sign-in until the day, which still counts. An earlier last day of an account that is not limited yet stays.</summary>
    Task<LeaverAccessOutcome> LimitAsync(Guid userId, DateOnly until, string reason, CancellationToken cancellationToken);

    /// <summary>How it stands with the limited sign-in of the account; null when the account is not limited.</summary>
    Task<LeaverAccessState?> StateAsync(Guid userId, CancellationToken cancellationToken);
}
