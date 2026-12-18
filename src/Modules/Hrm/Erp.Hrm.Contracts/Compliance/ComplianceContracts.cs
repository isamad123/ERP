namespace Erp.Hrm.Contracts.Compliance;

/// <summary>
/// Permissions of the compliance calendar and registers (slice S1.46a, CR-102 S1.46a detail; FR-HRM-CPL-01, CPL-02, CPL-04). The generated writes of the obligation, task and template tables are
/// closed: the compliance services write them; the codes the generated writes had are kept. Reads are generated (data scope by company; a task is also seen by the user it is given to).
/// </summary>
public static class CompliancePermissions
{
    public const string ObligationsRead = "hrm.compliance_obligations.read";
    public const string ObligationsCreate = "hrm.compliance_obligations.create";
    public const string ObligationsUpdate = "hrm.compliance_obligations.update";
    public const string ObligationsDelete = "hrm.compliance_obligations.delete";

    public const string TasksRead = "hrm.compliance_tasks.read";

    /// <summary>File a task with its proof, mark it not applicable, or give it to a person.</summary>
    public const string TasksUpdate = "hrm.compliance_tasks.update";

    public const string TemplatesRead = "hrm.statutory_return_templates.read";
    public const string TemplatesCreate = "hrm.statutory_return_templates.create";
    public const string TemplatesUpdate = "hrm.statutory_return_templates.update";
    public const string TemplatesDelete = "hrm.statutory_return_templates.delete";

    /// <summary>Run a register (muster roll, wage register) and export it. The register's own data keeps its permissions (attendance reports, payroll results, the salary class).</summary>
    public const string RegistersRun = "hrm.compliance_registers.run";

    /// <summary>Read the compliance risk dashboard (S1.75c, FR-HRM-CPL-03). Each category also needs the permission and scope of the data behind it (pay runs, employments, compliance tasks).</summary>
    public const string RiskRead = "hrm.compliance_risk.read";

    /// <summary>Every code declared in permissions.json for compliance (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } =
        [ObligationsCreate, ObligationsUpdate, ObligationsDelete, TasksUpdate, TemplatesCreate, TemplatesUpdate, TemplatesDelete, RegistersRun, RiskRead];
}

/// <summary>Events, jobs and owner types of the compliance calendar (slice S1.46a). Payloads are snake_case for the notification catalogue.</summary>
public static class ComplianceEvents
{
    public const string TaskAggregateType = "hrm.compliance_task";
    public const string OwnerType = "hrm.compliance_tasks";

    /// <summary>A reminder before or on the due date of an open task (CR-102).</summary>
    public const string Due = "hrm.compliance.due";

    /// <summary>An open task is past its due date (for HR; the owner is told too).</summary>
    public const string Overdue = "hrm.compliance.overdue";

    public const string DailyJob = "hrm.compliance_daily";

    /// <summary>The export type of a register (the export engine's reader code).</summary>
    public const string RegisterExportType = "hrm.cpl_register";

    /// <summary>The pack object type of a return or register template (CR-102).</summary>
    public const string PackObjectType = "statutory_return_template";
}
