using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Identity;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>Who is asked to act on a compliance task: the person it was given to, or, while nobody has it, whoever holds the owner role of its obligation for the company.</summary>
internal static class ComplianceAsked
{
    public static async Task<bool> IsAskedAsync(HrmDbContext db, IRoleDirectory roles, ComplianceTask task, Guid userId, DateTimeOffset now, CancellationToken ct) =>
        task.OwnerUserId is { } owner ? owner == userId : (await ObligationsAsync(db, roles, userId, now, ct).ConfigureAwait(false)).Contains(task.ObligationId);

    /// <summary>The obligations whose owner role the person holds, for the obligation's company.</summary>
    public static async Task<List<Guid>> ObligationsAsync(HrmDbContext db, IRoleDirectory roles, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        var assignments = await roles.AssignmentsOfAsync(userId, now, null, ct).ConfigureAwait(false);
        var roleIds = assignments.Select(a => a.RoleId).Distinct().ToList();
        if (roleIds.Count == 0)
        {
            return [];
        }

        var candidates = await db.Set<ComplianceObligation>().AsNoTracking().Where(o => o.OwnerRoleId != null && roleIds.Contains(o.OwnerRoleId.Value))
            .Select(o => new { o.Id, o.CompanyId, Role = o.OwnerRoleId!.Value }).ToListAsync(ct).ConfigureAwait(false);
        return [.. candidates.Where(o => assignments.Any(a => a.RoleId == o.Role && (a.CompanyId is null || a.CompanyId == o.CompanyId))).Select(o => o.Id)];
    }
}
