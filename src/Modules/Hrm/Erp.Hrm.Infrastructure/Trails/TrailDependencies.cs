using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>Where the set-up of work trails names a role or a custom field (S1.74d2; FR-ADM-NAV-06, R-2192). Here and not in <see cref="HrmDependencies"/>, because only this folder names a trail (CR-199). It reads rules, never a position.</summary>
internal sealed class TrailDependencies : IDependencySource
{
    public IReadOnlyList<DependencyTarget> Targets => [];

    public IReadOnlyList<DependencyQuery> Queries { get; } =
    [
        new(DependencyKinds.Role, "trail_rules", "hrm.trails.configure", """
            select null::jsonb, p.company_id from hrm.trail_policies p where p.version_no = (select max(n.version_no) from hrm.trail_policies n where n.company_id = p.company_id)
              and jsonb_path_exists(p.viewers, '$[*].role ? (@ == $code)', jsonb_build_object('code', $2))
            """),
        HrmDependencies.Rule("trail_assignment", "hrm.trails.assign", "rule", "select null::jsonb, company_id from hrm.trail_assignments where withdrawn_at is null and valid_to > $4 and {0}"),
    ];
}
