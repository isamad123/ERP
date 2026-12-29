using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Infrastructure.Attendance.Location;
using Erp.Hrm.Infrastructure.Compensation;
using Erp.Hrm.Infrastructure.Employments.IdCards;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Policies;

/// <summary>
/// Where HR uses roles, templates, custom fields and its own policies (S1.74d2; FR-ADM-NAV-06, R-2192). The test <c>DependencyCoverageTests</c> walks the database: a new foreign key to one of these objects, or a new
/// column that may hold their codes, has to be named here or on its list of columns that hold none.
/// </summary>
internal sealed class HrmDependencies : IDependencySource
{
    private const string Role = DependencyKinds.Role;
    private const string Template = DependencyKinds.Template;
    private const string Policy = DependencyKinds.Policy;
    private const string Employments = "hrm.employments";
    private const string CaseTypes = "hrm.case_types.manage";

    public IReadOnlyList<DependencyTarget> Targets { get; } = [new(Policy, "hrm.policies.read", "select code, null::text, company_id from hrm.policies where id = $1 and not is_deleted")];

    public IReadOnlyList<DependencyQuery> Queries { get; } =
    [
        new(Policy, "policy_assignment", "hrm.policy_assignments.read", "select null::jsonb, company_id from hrm.policy_assignments where policy_id = $1 and (valid_to is null or valid_to > $4)"),
        new(Policy, "loan_type", "hrm.loan_types.read", "select name_i18n, company_id from hrm.loan_types where policy_id = $1 and is_active and not is_deleted"),
        new(Policy, "expense_category", "hrm.expense_categories.read", "select name_i18n, company_id from hrm.expense_categories where policy_id = $1 and is_active and not is_deleted"),
        new(Policy, "shift", "hrm.shifts.read", "select name_i18n, company_id from hrm.shifts where policy_id = $1 and is_active and not is_deleted and (valid_to is null or valid_to > $4)"),

        new(Role, "checklist", "hrm.checklist_templates.read", """
            select t.name_i18n, t.company_id from hrm.checklist_templates t where t.is_active and not t.is_deleted
              and exists (select 1 from hrm.checklist_template_items i where i.template_id = t.id and i.owner_role_id = $1 and i.retired_at is null)
            """),
        new(Role, "open_checklist", "hrm.checklists.read", """
            select null::jsonb, c.company_id from hrm.checklists c where exists (select 1 from hrm.checklist_items i where i.checklist_id = c.id and i.owner_role_id = $1 and i.status = 'pending')
            """),
        new(Role, "obligation", "hrm.compliance_obligations.read", "select name_i18n, company_id from hrm.compliance_obligations where owner_role_id = $1 and is_active"),
        new(Role, "location_purpose", "hrm.location_purposes.read", "select jsonb_build_object('en', purpose), null::uuid from hrm.location_purposes where access_roles ? $2 and status <> 'retired'"),
        new(Role, "pipeline", "hrm.pipelines.read", """
            select p.name_i18n, p.company_id from hrm.pipelines p where p.is_active and not p.is_deleted
              and exists (select 1 from hrm.pipeline_stages s where s.pipeline_id = p.id and s.active and s.owner_role = $2)
            """),

        new(Template, "return_template", "hrm.statutory_return_templates.read", """
            select name_i18n, company_id from hrm.statutory_return_templates where is_active and lower(layout ->> 'documentTemplate') = lower($2) and $3 = 'hrm.statutory_returns'
            """),
        new(Template, "case_type", CaseTypes, """
            select name_i18n, company_id from hrm.case_types where status = 'active' and $3 = 'hrm.case_notes' and jsonb_path_exists(templates, '$.*[*] ? (@ == $code)', jsonb_build_object('code', lower($2)))
            """),
        new(Template, "letter_type", "cfg.option_lists.read", $"""
            select i.label_i18n, null::uuid from cfg.option_list_items i join cfg.option_lists l on l.id = i.list_id
            where l.code = '{LetterEvents.TypeList}' and i.is_active and $3 = '{LetterEvents.OwnerType}' and '{LetterEvents.TemplatePrefix}' || i.code = lower($2)
            """),
        // Documents the product makes by a fixed code: without the template there is no payslip, card or statement.
        new(Template, "product", "doc.templates.read", $"""
            select null::jsonb, null::uuid where (lower($2), $3) in (('{PayslipEvents.TemplateCode}', '{PayslipEvents.OwnerType}'), ('{IdCardDocuments.TemplateCode}', '{IdCardDocuments.OwnerType}'),
              ('{FundStatementReader.TemplateCode}', '{FundStatementReader.EntityType}'), ('{RewardsStatementReader.TemplateCode}', '{RewardsStatementReader.EntityType}'),
              ('{LocationPurposeService.DpiaCode}', '{LocationDpiaData.EntityType}'))
            """),

        Rule("policy", "hrm.policy_assignments.read", "a.rule", """
            select p.name_i18n, p.company_id from hrm.policies p where not p.is_deleted
              and exists (select 1 from hrm.policy_assignments a where a.policy_id = p.id and (a.valid_to is null or a.valid_to > $4) and {0})
            """),
        // Contributions, gratuity and company funds hold rules inside their own parameters.
        Rule("policy_rule", "hrm.policies.read", "v.parameters", """
            select p.name_i18n, p.company_id from hrm.policies p where not p.is_deleted
              and exists (select 1 from hrm.policy_versions v where v.policy_id = p.id and v.status in ('active', 'draft') and (v.valid_to is null or v.valid_to > $4) and {0})
            """),
        Rule("checklist", "hrm.checklist_templates.read", "applies_rule", "select name_i18n, company_id from hrm.checklist_templates where is_active and not is_deleted and {0}"),
        Rule("training_rule", "hrm.mandatory_training_rules.read", "r.applies_rule", """
            select c.name_i18n, r.company_id from hrm.mandatory_training_rules r join hrm.courses c on c.id = r.course_id where r.status = 'active' and {0}
            """),
        Rule("review_cycle", "hrm.review_cycles.read", "eligibility_rule", "select jsonb_build_object('en', name), company_id from hrm.review_cycles where status <> 'closed' and {0}"),
        Rule("increment_cycle", "hrm.increment_cycles.read", "eligibility_rule", "select jsonb_build_object('en', name), company_id from hrm.increment_cycles where status not in ('applied', 'closed') and {0}"),
        Rule("benefit_plan", "hrm.benefit_plans.read", "eligibility_rule", "select name_i18n, company_id from hrm.benefit_plans where is_active and not is_deleted and {0}"),
        Rule("leave_restriction", "hrm.leave_restrictions.read", "applies_rule", "select name_i18n, company_id from hrm.leave_restrictions where is_active and not is_deleted and (to_date is null or to_date >= $4) and {0}"),
        Rule("site_rule", "hrm.site_applicability.read", "rule", "select null::jsonb, company_id from hrm.site_applicability where (valid_to is null or valid_to > $4) and {0}"),
        Rule("field_journey", "hrm.field_journeys.read", "rule", "select null::jsonb, company_id from hrm.field_journeys where withdrawn_at is null and (valid_to is null or valid_to > $4) and {0}"),
        new(DependencyKinds.CustomField, "task_recurrence", TaskPermissions.TemplatesManage, "select null::jsonb, company_id from hrm.task_recurrences where status = 'active' and $3 = 'hrm.tasks' and jsonb_exists(custom_values, $2)"),
    ];

    /// <summary>A place that holds an assignment rule (<c>PolicyRules</c>): a condition on a custom field of the employment, at any depth of the column.</summary>
    internal static DependencyQuery Rule(string usedBy, string permission, string column, string sql) => new(DependencyKinds.CustomField, usedBy, permission,
        sql.Replace("{0}", $"$3 = '{Employments}' and jsonb_path_exists({column}, '$.** ? (@.attribute == \"custom\" && @.field == $field)', jsonb_build_object('field', $2))", StringComparison.Ordinal));
}
