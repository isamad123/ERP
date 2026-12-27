using Erp.Kernel.Contracts.Access;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// What a support grant's <c>configuration</c> area may read in the kernel's modules (slice S1.63b review H2 and M2, R-762): configuration only. Records that keep
/// copies of people's values or of amounts outside classed columns (approval-route values and history, task comments, imported rows and their errors, job
/// parameters and logs, in-app messages, generated documents, setting history) are excluded with the reason.
/// </summary>
public static class KernelSupportReadable
{
    public static SupportReadable List { get; } = new("kernel",
    [
        "cfg.custom_field_defs.read", "cfg.custom_objects.read", "cfg.feature_flag_overrides.read", "cfg.installed_packs.read", "cfg.labels.read", "cfg.licence.read", "cfg.numbering_schemes.read",
        "cfg.numbering_voids.read", "cfg.option_list_items.read", "cfg.option_lists.read", "cfg.pack_items.read", "cfg.setting_values.read", "cfg.setup_tasks.read",
        "cfg.text_overrides.read", "cfg.field_classifications.read", "cfg.home_layouts.read",
        "doc.retention_rules.read", "doc.printers.read", "doc.template_versions.read", "doc.templates.read",
        "itg.account_mappings.read", "itg.import_templates.read",
        "job.definitions.read",
        "ntf.catalogue.read", "ntf.preferences.read", "ntf.subscriptions.read", "ntf.templates.read",
        "org.branches.read", "org.companies.read", "org.company_relationships.read", "org.fiscal_calendars.read", "org.fiscal_periods.read", "ref.currencies.read", "cfg.translations.read", "cfg.status_models.read", "cfg.status_model_rules.read", "ref.exchange_rate_types.read", "ref.exchange_rates.read", "org.locations.read", "org.org_hierarchies.read", "org.org_unit_links.read", "org.org_unit_types.read", "org.org_units.read",
        "ref.banks.read", "ref.calendars.read", "ref.holidays.read",
        "wf.workflow_definitions.read", "wf.workflow_versions.read",
    ],
    new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cfg.custom_records.read"] = "a custom record holds whatever the customer keeps in it",
        ["doc.print_jobs.read"] = "a job names the documents of people and the reason typed for a reprint",
        ["wf.workflow_instances.read"] = "a route's values copy the request: amounts of pay runs, loans and write-offs, people's proposed changes (review H2)",
        ["wf.workflow_history.read"] = "the history keeps the route's values at every step (review H2)",
        ["wf.workflow_tasks.read"] = "deciders' comments are free text about people",
        ["itg.import_batches.read"] = "a batch names the uploaded file and its problems; its rows are people's values",
        ["itg.import_batch_rows.read"] = "imported rows are the file's values, people included",
        ["itg.import_batch_errors.read"] = "problem messages quote the imported file's values",
        ["itg.export_jobs.read"] = "exports are never open to support; their list names what was taken out",
        ["itg.report_schedules.read"] = "a schedule names its recipients and the filter of an export of people's records (S1.74b2)",
        ["itg.report_schedule_runs.read"] = "runs name recipients and exports (S1.74b2)",
        ["itg.webhook_endpoints.read"] = "an endpoint's address names the customer's outside systems (S1.74b)",
        ["itg.webhook_deliveries.read"] = "a delivery keeps the event's payload and the receiver's answer (S1.74b)",
        ["itg.webhook_attempts.read"] = "attempts belong to deliveries to the customer's outside systems (S1.74b)",
        ["itg.connectors.read"] = "connector set-up names the customer's outside systems and credential references",
        ["job.runs.read"] = "run parameters and errors quote the values a job worked on",
        ["job.run_logs.read"] = "log messages quote the values a job worked on",
        ["ntf.in_app_items.read"] = "notification texts are about people (leave, pay, documents)",
        ["doc.generated_documents.read"] = "documents made from people's records (letters, payslips, statements)",
        ["cfg.setting_value_history.read"] = "earlier values with who changed them; the current values are readable",
    });
}
