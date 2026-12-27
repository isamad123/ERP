using Erp.Kernel.Contracts.Metadata;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>Where the kernel uses roles, groups, custom fields, option lists and templates (S1.74d2; FR-ADM-NAV-06, R-2192). Only what is in force or waiting to be: ended and retired uses are history.</summary>
public sealed class KernelDependencies : IDependencySource
{
    private const string Role = DependencyKinds.Role;
    private const string UserGroup = DependencyKinds.UserGroup;
    private const string CustomField = DependencyKinds.CustomField;
    private const string OptionList = DependencyKinds.OptionList;
    private const string Template = DependencyKinds.Template;

    private const string RoutesRead = "wf.workflow_definitions.read";
    private const string RulesRead = "ntf.subscriptions.read";

    public IReadOnlyList<DependencyTarget> Targets { get; } =
    [
        new(Role, "iam.roles.read", "select code, null::text, null::uuid from iam.roles where id = $1 and not is_deleted"),
        new(UserGroup, "iam.user_groups.read", "select code, null::text, null::uuid from iam.user_groups where id = $1 and not is_deleted"),
        new(CustomField, "cfg.custom_field_defs.read", "select field_key, entity_type, null::uuid from cfg.custom_field_defs where id = $1"),
        new(OptionList, "cfg.option_lists.read", "select code, null::text, null::uuid from cfg.option_lists where id = $1"),
        new(Template, "doc.templates.read", "select code, entity_type, company_id from doc.templates where id = $1"),
    ];

    public IReadOnlyList<DependencyQuery> Queries { get; } =
    [
        new(Role, "person", "iam.user_roles.read", "select null::jsonb, null::uuid from iam.user_roles where role_id = $1 and (valid_to is null or valid_to > $4) group by user_id"),
        new(Role, "user_group", "iam.user_group_roles.read", """
            select g.name_i18n, null::uuid from iam.user_groups g
            where not g.is_deleted and exists (select 1 from iam.user_group_roles r where r.group_id = g.id and r.role_id = $1 and (r.valid_to is null or r.valid_to > $4))
            """),
        new(Role, "approval_route", RoutesRead, """
            select d.name_i18n, null::uuid from wf.workflow_definitions d where exists (select 1 from wf.workflow_versions v
              where v.definition_id = d.id and v.status in ('active', 'draft') and jsonb_path_exists(v.definition, '$.**.role ? (@ == $code)', jsonb_build_object('code', $2)))
            """),
        new(Role, "notification_rule", RulesRead, "select jsonb_build_object('en', coalesce(name, event_code)), company_id from ntf.subscriptions where audience -> 'roles' ? lower($2)"),
        new(Role, "custom_object", "cfg.custom_objects.read", "select name_i18n, null::uuid from cfg.custom_objects where read_roles ? $2 or write_roles ? $2"),
        new(Role, "home_setup", "cfg.home_layouts.read", "select null::jsonb, null::uuid from cfg.home_layouts where role_id = $1"),
        new(Role, "list_view", "cfg.saved_views.share", "select jsonb_build_object('en', name), null::uuid from cfg.saved_views where role_id = $1"),
        new(Role, "setting", "cfg.setting_values.read", """
            select jsonb_build_object('en', setting_key), null::uuid from cfg.setting_values
            where layer = 'role' and scope_id = $1
            """),
        new(Role, "security_alert", "iam.security_alerts.read", "select jsonb_build_object('en', name), null::uuid from iam.security_alert_rules where $2 = any(recipient_role_codes) and ended_at is null"),
        new(Role, "open_task", "wf.workflow_tasks.read", "select null::jsonb, null::uuid from wf.workflow_tasks where assignee_role_id = $1 and status = 'pending'"),
        new(UserGroup, "person", "iam.user_groups.read", "select null::jsonb, null::uuid from iam.user_group_members where group_id = $1"),
        new(UserGroup, "notification_rule", RulesRead, "select jsonb_build_object('en', coalesce(name, event_code)), company_id from ntf.subscriptions where audience -> 'groups' ? $1::text"),
        new(UserGroup, "feature_flag", "cfg.feature_flag_overrides.read", "select jsonb_build_object('en', flag_key), null::uuid from cfg.feature_flag_overrides where layer = 'user_group' and scope_id = $1"),
        new(OptionList, "custom_field", "cfg.custom_field_defs.read", "select label_i18n, null::uuid from cfg.custom_field_defs where option_list_id = $1 and status = 'active'"),
        new(OptionList, "product", "cfg.option_lists.read", "select null::jsonb, null::uuid from cfg.option_lists where id = $1 and is_system"),
        new(CustomField, "saved_view", "cfg.saved_views.share", """
            select case when role_id is not null then jsonb_build_object('en', name) end, null::uuid from cfg.saved_views where list_key = $3 and position('"custom.' || $2 || '"' in definition::text) > 0
            """),
        new(CustomField, "file_exchange", "itg.file_exchanges.manage", """
            select jsonb_build_object('en', name), company_id from itg.file_exchanges where source = $3 and position('"custom.' || $2 || '"' in definition::text) > 0
            """),
        new(CustomField, "role", "iam.field_policies.read", """
            select r.name_i18n, null::uuid from iam.roles r where not r.is_deleted
              and exists (select 1 from iam.field_policies p where p.role_id = r.id and p.resource_type = $3 and p.field_key = 'custom.' || $2)
            """),
        new(CustomField, "template", "doc.templates.read", """
            select t.name_i18n, t.company_id from doc.templates t where t.entity_type = $3 and t.is_active
              and exists (select 1 from doc.template_versions v where v.template_id = t.id and v.status in ('active', 'draft') and v.body ~ ('\mcustom\.' || $2 || '\M'))
            """),
        new(CustomField, "import_template", "itg.import_templates.read", """
            select name_i18n, null::uuid from itg.import_templates where entity_type = $3 and is_active and position('"custom.' || $2 || '"' in mapping::text) > 0
            """),
        new(CustomField, "report_schedule", "itg.report_schedules.read", """
            select jsonb_build_object('en', name), company_id from itg.report_schedules where source = $3 and position('"custom.' || $2 || '"' in definition::text) > 0
            """),
        new(Template, "letterhead", "doc.templates.read", "select null::jsonb, null::uuid from doc.templates where id = $1 and kind = 'part' and lower(code) = 'letterhead' and is_active"),
        new(Template, "bank_account", "org.company_bank_accounts.read", """
            select null::jsonb, company_id from org.company_bank_accounts where not is_deleted and salary_file_format = $2 and $2 is not null
            """),
    ];
}
