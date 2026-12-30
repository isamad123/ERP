using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Kernel.Application.Access;

/// <summary>A role as a chip in the user list: id, code and the names by language.</summary>
public sealed record RoleChip(Guid RoleId, string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>One row of the administrator's user list (slice S1.13a, FR-ADM-USR-01).</summary>
public sealed record UserOverviewItem(
    Guid Id,
    string Username,
    string DisplayName,
    string Email,
    string Status,
    DateTimeOffset? LastLoginAt,
    Guid? DefaultCompanyId,
    DateOnly? AccessValidTo,
    bool HasMfa,
    IReadOnlyList<RoleChip> Roles,
    IReadOnlyList<Guid> CompanyIds,
    bool AllCompanies)
{
    /// <summary>The last day of the account is over (S1.94b): it no longer signs in, whatever its status says until the daily job has run.</summary>
    public bool AccessEnded { get; init; }

    /// <summary>The box "needs an authenticator app" is ticked (G28, FR-ADM-USR-21).</summary>
    public bool MfaRequired { get; init; }

    /// <summary>
    /// A person of another company, found by the whole user name or address by somebody who gives roles (R-3345): only name, user name, address and status are answered, and the person can be given a
    /// role for the caller's own company.
    /// </summary>
    public bool OfAnotherCompany { get; init; }
}

/// <summary>A page of the user list; <see cref="Next"/> is the cursor of the next page (null on the last).</summary>
public sealed record UserOverviewPage(IReadOnlyList<UserOverviewItem> Items, string? Next);

/// <summary>Filters of the user list. Every value is optional; <see cref="Status"/> is one of the five account statuses.</summary>
public sealed record UserOverviewQuery(string? Search, string? Status, Guid? RoleId, Guid? CompanyId, bool? HasMfa, string? Cursor, int Limit);

public sealed record UserRoleLine(
    Guid AssignmentId, Guid RoleId, string RoleCode, IReadOnlyDictionary<string, string> RoleName, Guid? CompanyId,
    DateOnly ValidFrom, DateOnly? ValidTo, string? Reason, bool InForce)
{
    /// <summary>Who gave the role (a person's own assignment; slice S1.63c, FR-KRN-IAM-16).</summary>
    public Guid? AssignedBy { get; init; }

    public string? AssignedByName { get; init; }

    /// <summary>Who approved it when it was held for a second person; empty otherwise.</summary>
    public Guid? ApprovedBy { get; init; }

    public string? ApprovedByName { get; init; }
}

public sealed record UserGroupLine(Guid GroupId, string Code, IReadOnlyDictionary<string, string> Name, IReadOnlyList<UserRoleLine> Roles);

public sealed record UserScopeLine(string Resource, Guid DataScopeId, string ScopeCode, string ScopeKind, IReadOnlyDictionary<string, string> ScopeName, string RoleCode, string Source);

public sealed record UserDelegationLine(Guid Id, Guid FromUserId, string FromName, Guid ToUserId, string ToName, DateTimeOffset ValidFrom, DateTimeOffset ValidTo, string Status, string? Reason);

/// <summary>A second factor: method and dates only. The secret never leaves the server.</summary>
public sealed record UserMfaLine(Guid Id, string Kind, string? Label, string Status, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>
/// The box "needs an authenticator app" of one user, and why it is as it is (G28, R-3451, R-3452). <see cref="ByHand"/>: an administrator ticked it. <see cref="ForEverybody"/> and <see cref="Roles"/>: what ticks it otherwise.
/// <see cref="Unticked"/>: it was unticked with approval, on <see cref="DecidedAt"/>. <see cref="Waiting"/>: a request to untick it waits for a second person. <see cref="SetUpBy"/>: the day the app must be set up, while there is none.
/// </summary>
public sealed record UserAuthenticatorBox(bool Required, bool ByHand, bool ForEverybody, IReadOnlyList<RoleChip> Roles, bool Unticked, DateTimeOffset? DecidedAt, bool Waiting, DateTimeOffset? SetUpBy);

public sealed record UserDeviceLine(Guid Id, string? Label, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt);

/// <summary>Everything the user record shows beside the profile (FR-ADM-USR-04).</summary>
public sealed record UserAccessView(
    Guid UserId,
    IReadOnlyList<UserRoleLine> Roles,
    IReadOnlyList<UserGroupLine> Groups,
    IReadOnlyList<UserScopeLine> Scopes,
    IReadOnlyList<UserDelegationLine> Delegations,
    IReadOnlyList<UserMfaLine> MfaDevices,
    IReadOnlyList<UserDeviceLine> TrustedDevices)
{
    /// <summary>The last day of the account is over (S1.94b); see <see cref="UserOverviewItem.AccessEnded"/>.</summary>
    public bool AccessEnded { get; init; }

    /// <summary>The box "needs an authenticator app" (G28).</summary>
    public UserAuthenticatorBox? Authenticator { get; init; }

    /// <summary>A person who left: the sign-in reaches only their own settlement, payslips and tax certificates (gap part G24, R-3861).</summary>
    public bool Leaver { get; init; }
}

/// <summary>A person in a picker: name, username and id only (slice S1.13 ruling Q7).</summary>
public sealed record PersonLookupItem(Guid Id, string DisplayName, string Username);

/// <summary>The administrator's views over users and the small people lookup (slice S1.13a).</summary>
public interface IUserConsoleService
{
    /// <summary>The permissions whose screens need a person picker (ruling Q7): the administrator's and the approver's. The lookup answers the people of the companies one of them covers.</summary>
    static readonly IReadOnlyList<string> LookupPermissions =
    [
        "iam.users.read", IdentityPermissions.ChangeStatus, WorkflowPermissions.TasksReassign, WorkflowPermissions.DelegationsCreate, AccessControlPermissions.AssignRoles,
    ];

    Task<UserOverviewPage> OverviewAsync(UserOverviewQuery query, CancellationToken cancellationToken);

    /// <summary>Null when the user does not exist or belongs to a company the caller's right does not cover.</summary>
    Task<UserAccessView?> AccessAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Active users of the companies the caller's right covers (<see cref="LookupPermissions"/>), 20 at a time.</summary>
    Task<IReadOnlyList<PersonLookupItem>> PeopleAsync(string? search, CancellationToken cancellationToken);

    /// <summary>Ends one session of a user (FR-KRN-IAM-04). False when the user does not exist; an unknown session counts as already ended.</summary>
    Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, string? reason, CancellationToken cancellationToken);

    /// <summary>Removes one remembered browser of a user (FR-ADM-USR-24). False when the user does not exist.</summary>
    Task<bool> RemoveTrustedDeviceAsync(Guid userId, Guid deviceId, string? reason, CancellationToken cancellationToken);
}
