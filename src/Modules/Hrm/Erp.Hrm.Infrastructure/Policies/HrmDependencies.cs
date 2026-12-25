using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Policies;

/// <summary>Where HR uses roles, templates, custom fields and its own policies (S1.74d2; FR-ADM-NAV-06, R-2192).</summary>
internal sealed class HrmDependencies : IDependencySource
{
    private const string Policy = DependencyKinds.Policy;
    private const string Obligations = "hrm.compliance_obligations.read";

    public IReadOnlyList<DependencyTarget> Targets { get; } = [new(Policy, "hrm.policies.read", "select code, null::text, company_id from hrm.policies where id = $1 and not is_deleted")];

    public IReadOnlyList<DependencyQuery> Queries { get; } =
    [
        new(Policy, "policy_assignment", "hrm.policy_assignments.read", "select null::jsonb, company_id from hrm.policy_assignments where policy_id = $1 and (valid_to is null or valid_to >= current_date)"),
        new(Policy, "loan_type", "hrm.loan_types.read", "select name_i18n, company_id from hrm.loan_types where policy_id = $1 and is_active and not is_deleted"),
        new(Policy, "expense_category", "hrm.expense_categories.read", "select name_i18n, company_id from hrm.expense_categories where policy_id = $1 and is_active and not is_deleted"),
        new(Policy, "shift", "hrm.shifts.read", "select name_i18n, company_id from hrm.shifts where policy_id = $1 and is_active and not is_deleted and (valid_to is null or valid_to >= current_date)"),
        new(DependencyKinds.Role, "checklist", "hrm.checklist_templates.read", """
            select t.name_i18n, t.company_id from hrm.checklist_templates t where t.is_active and not t.is_deleted
              and exists (select 1 from hrm.checklist_template_items i where i.template_id = t.id and i.owner_role_id = $1 and i.retired_at is null)
            """),
        new(DependencyKinds.Role, "obligation", Obligations, "select name_i18n, company_id from hrm.compliance_obligations where owner_role_id = $1 and is_active"),
        new(DependencyKinds.Template, "obligation", Obligations, "select name_i18n, company_id from hrm.compliance_obligations where return_template_id = $1 and is_active"),
        new(DependencyKinds.CustomField, "policy", "hrm.policy_assignments.read", """
            select p.name_i18n, p.company_id from hrm.policies p where $3 = 'hrm.employments' and exists (select 1 from hrm.policy_assignments a
              where a.policy_id = p.id and (a.valid_to is null or a.valid_to >= current_date) and jsonb_path_exists(a.rule, '$.conditions[*] ? (@.attribute == "custom" && @.field == $field)', jsonb_build_object('field', $2)))
            """),
    ];
}
