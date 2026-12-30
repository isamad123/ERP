using System.Data.Common;

namespace Erp.Kernel.Contracts.Identity;

/// <summary>
/// What a module may ask about the customer's roles (slice S1.25a, ruling Q3; CR-081 S1.25a detail): the kernel owns <c>iam.roles</c> and <c>iam.user_roles</c> and modules may not
/// read them (D-10), so the HR module asks here who holds a role. Ids and codes only; every answer is for a company and a moment. A role assignment for all companies counts for each company.
/// </summary>
public interface IRoleDirectory
{
    /// <summary>The code of an active role, or null when there is no such role (or it is switched off or deleted).</summary>
    Task<string?> CodeOfActiveAsync(Guid roleId, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>The ids of the active users holding the role in the company at the moment.</summary>
    Task<IReadOnlyList<Guid>> HoldersAsync(Guid roleId, Guid companyId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>The ids of the active users a role gives one of the permissions for the company at the moment, directly or through a group (R-3480, additive).</summary>
    Task<IReadOnlyList<Guid>> HoldersOfPermissionsAsync(IReadOnlyCollection<string> permissions, Guid companyId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>The active roles the user holds at the moment, each with the company it is for (null: every company).</summary>
    Task<IReadOnlyList<RoleAssignment>> AssignmentsOfAsync(Guid userId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Whether an active person other than <paramref name="exceptUserId"/> holds the permission for the company at the moment, by a role of their own or of a group (G23, R-3636, additive): for a
    /// step nobody does alone where there is a second person who can. Only a role that reaches every record of <paramref name="resource"/> in the company counts: whoever holds the right for their own
    /// records or for a part of the company could not take the step (review G23 R-3801).
    /// </summary>
    Task<bool> AnybodyElseHoldsAsync(string permission, string resource, Guid companyId, Guid exceptUserId, DateTimeOffset at, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>The active roles with these codes, with their names, for a module whose own rules name roles (S1.81b, R-1949, additive); a code that is not in use is left out.</summary>
    Task<IReadOnlyList<RoleInfo>> FindAsync(IReadOnlyCollection<string> codes, CancellationToken cancellationToken);

    /// <summary>
    /// Every active role by code, with its id and names only (R-3262, additive): for a module's own answer that offers a role to choose, so that choosing one does not need the
    /// right to read roles, which also shows what each of them may do.
    /// </summary>
    Task<IReadOnlyList<RoleChoice>> ActiveAsync(CancellationToken cancellationToken);
}

/// <summary>A role in use: its code, the shipped role it was copied from (null when the customer made it) and its name in each language.</summary>
public sealed record RoleInfo(string Code, string? BaselineCode, IReadOnlyDictionary<string, string> Name);

/// <summary>A role to choose: its id, code and name in each language, never what it may do or who holds it.</summary>
public sealed record RoleChoice(Guid Id, string Code, IReadOnlyDictionary<string, string> Name);

/// <summary>One role a user holds, for one company or (<paramref name="CompanyId"/> null) for all of them.</summary>
public sealed record RoleAssignment(Guid RoleId, Guid? CompanyId);
