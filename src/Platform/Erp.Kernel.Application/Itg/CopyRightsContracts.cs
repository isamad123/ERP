using Erp.Kernel.Application.Access;

namespace Erp.Kernel.Application.Itg;

public sealed record CopyRole(Guid Id, IReadOnlyDictionary<string, string> Name);

/// <summary>A role that waits for a second person: who gets it, which one, who asked.</summary>
public sealed record CopyRoleWaiting(Guid RequestId, string? RequestedByName, IReadOnlyDictionary<string, string>? Person, IReadOnlyDictionary<string, string>? Role, string? Reason, bool Mine, bool CanApprove, string? ApproveProblem);

/// <summary>What the page of the copy needs to give a role. <paramref name="MayGive"/>: the caller may; without it there are no roles here.</summary>
public sealed record CopyRights(bool MayGive, IReadOnlyList<CopyRole> Roles, IReadOnlyList<CopyRoleWaiting> Waiting);

/// <summary>
/// The rights a full copy needs, for a customer who is closed (G19, R-3724): the copy holds what its maker may read, and a closed customer's pages for users and approvals do not open any more. Only for a closed
/// customer, and only a role for all companies; every check is the ordinary one of giving a role and of approving it.
/// </summary>
public interface ICopyRights
{
    Task<CopyRights> GetAsync(CancellationToken cancellationToken);

    /// <param name="user">The user name or the e-mail address of the person who shall make the copy.</param>
    /// <param name="roleId">The role, given for all companies.</param>
    /// <param name="reason">Why.</param>
    /// <param name="cancellationToken">Stops the call.</param>
    Task<AccessResult> GiveAsync(string? user, Guid? roleId, string? reason, CancellationToken cancellationToken);

    /// <summary>Approves a waiting role; any other waiting change is not found here.</summary>
    Task<AccessResult> ApproveAsync(Guid requestId, string? reason, CancellationToken cancellationToken);
}
