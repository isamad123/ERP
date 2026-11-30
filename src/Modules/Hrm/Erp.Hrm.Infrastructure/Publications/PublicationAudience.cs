using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>
/// Who a publication reaches (slice S1.24c, ruling Q7; FR-HRM-DOC-06): the company's active employments (and those on notice) whose attributes on the date meet the audience rule
/// (the S1.23a evaluator). Worked out at publication and again every day: a new joiner is added, a person who no longer meets the rule or has left is marked removed (an accepted paper stays
/// in the report), one who meets it again is brought back. The rows are written in the caller's context; the caller saves.
/// </summary>
internal static class PublicationAudience
{
    public sealed record Change(IReadOnlyList<PolicyAudience> Added, int Removed, int Restored);

    public static async Task<Change> RefreshAsync(HrmDbContext db, IOrgStructure org, PolicyPublication publication, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var rule = PublicationRules.ParseRule(publication.AudienceRule.RootElement).Rule ?? new PolicyRule([]);
        var people = await PolicyAttributeReader.CompanyAsync(db, publication.CompanyId, PublicationRules.AudienceStatuses, today, ct).ConfigureAwait(false);
        var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : new Dictionary<Guid, IReadOnlySet<Guid>>(await org.SubtreesAsync(roots, today, ct).ConfigureAwait(false));
        var meets = people.Where(p => PolicyRules.Evaluate(rule, p.Attributes, subtrees).Met).Select(p => p.Employment.Id).ToHashSet();
        var existing = await db.Set<PolicyAudience>().Where(a => a.PublicationId == publication.Id).ToListAsync(ct).ConfigureAwait(false);
        var byEmployment = existing.ToDictionary(a => a.EmploymentId);
        var added = new List<PolicyAudience>();
        var restored = 0;
        var removed = 0;
        foreach (var employmentId in meets)
        {
            if (!byEmployment.TryGetValue(employmentId, out var row))
            {
                var fresh = new PolicyAudience
                {
                    Id = Guid.CreateVersion7(now), CompanyId = publication.CompanyId, PublicationId = publication.Id, EmploymentId = employmentId, AddedOn = today,
                    RemindersSent = 0, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1,
                };
                db.Add(fresh);
                added.Add(fresh);
            }
            else if (row.RemovedAt is not null)
            {
                row.RemovedAt = null;
                row.UpdatedAt = now;
                row.UpdatedBy = actor;
                row.RowVersion++;
                restored++;
            }
        }

        foreach (var row in existing.Where(a => a.RemovedAt is null && !meets.Contains(a.EmploymentId)))
        {
            row.RemovedAt = now;
            row.UpdatedAt = now;
            row.UpdatedBy = actor;
            row.RowVersion++;
            removed++;
        }

        return new Change(added, removed, restored);
    }
}
