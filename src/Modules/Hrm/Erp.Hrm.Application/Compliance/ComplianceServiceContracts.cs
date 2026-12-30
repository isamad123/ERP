using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Compliance;

/// <summary>Body of create and update of an obligation (slice S1.46a Build item 1). Update replaces every field; <c>rowVersion</c> is required then.</summary>
public sealed record ObligationWrite(
    Guid? CompanyId,
    string? Code,
    IReadOnlyDictionary<string, string>? Name,
    string? Authority,
    JsonElement? Recurrence,
    JsonElement? LeadDays,
    Guid? OwnerRoleId,
    string? TemplateCode,
    DateOnly? StartsOn,
    DateOnly? EndsOn,
    string? Description,
    long? RowVersion);

/// <summary>The task list filters: <c>mine</c> is the tasks given to the caller, otherwise the tasks the caller's data scope allows. Dates filter the due date.</summary>
public sealed record ComplianceTaskQuery(Guid? CompanyId, string? Status, Guid? ObligationId, bool Mine, DateOnly? From, DateOnly? To, int Page, int PageSize);

/// <summary>File a task: the proof file (a clean file of the task's own attachments), the filing date and a reference.</summary>
public sealed record TaskFileRequest(Guid? FileId, DateOnly? FiledOn, string? Note, long? RowVersion);

/// <summary>Mark a task not applicable, with the reason.</summary>
public sealed record TaskReasonRequest(string? Reason, long? RowVersion);

/// <summary>Give a task to a person (null: back to the role).</summary>
public sealed record TaskAssignRequest(Guid? OwnerUserId, long? RowVersion);

/// <summary>The compliance calendar (slice S1.46a Build item 1; FR-HRM-CPL-01): obligations per legal entity, tasks per period, completion with a proof file.</summary>
public interface IComplianceService
{
    Task<PeopleResult> ListObligationsAsync(bool includeInactive, CancellationToken cancellationToken);

    Task<PeopleResult> GetObligationAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateObligationAsync(ObligationWrite request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateObligationAsync(Guid id, ObligationWrite request, CancellationToken cancellationToken);

    /// <summary>Switches an obligation off (open tasks of later periods are removed when nothing happened on them; the history stays).</summary>
    Task<PeopleResult> RetireObligationAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Makes the tasks of the obligation's periods now (the daily job does it for every obligation).</summary>
    Task<PeopleResult> GenerateAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> TasksAsync(ComplianceTaskQuery query, CancellationToken cancellationToken);

    Task<PeopleResult> FileAsync(Guid taskId, TaskFileRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> NotApplicableAsync(Guid taskId, TaskReasonRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> AssignAsync(Guid taskId, TaskAssignRequest request, CancellationToken cancellationToken);

    /// <summary>Counts of the caller's open tasks: due soon and overdue (the home tile and the HR queue).</summary>
    Task<PeopleResult> SummaryAsync(Guid? companyId, CancellationToken cancellationToken);
}

/// <summary>Body of create and update of a register or return template (slice S1.46a Build items 2 and 3).</summary>
public sealed record ReturnTemplateWrite(
    Guid? CompanyId,
    string? Code,
    IReadOnlyDictionary<string, string>? Name,
    string? Kind,
    string? RegisterKind,
    string? Authority,
    string? FileType,
    JsonElement? Layout,
    long? RowVersion);

/// <summary>Register and return templates (CPL-02, CPL-04): data only; a pack's template is kept apart from the customer's change of it (POL-06).</summary>
public interface IReturnTemplateService
{
    Task<PeopleResult> ListAsync(string? kind, bool includeInactive, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(ReturnTemplateWrite request, CancellationToken cancellationToken);

    Task<PeopleResult> UpdateAsync(Guid id, ReturnTemplateWrite request, CancellationToken cancellationToken);

    Task<PeopleResult> RetireAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>
/// Read-only list of the loaded return and tax-certificate template objects (R-582, ruling R-581; no editing, no new table): each template per company and version with its status, the pack it came from,
/// the pack object's validation record and whether its document layout has an active template in English and Urdu. A person without the pack read right still gets the templates, without origin and validation.
/// </summary>
public interface IReturnObjectCatalogue
{
    Task<PeopleResult> ListAsync(CancellationToken cancellationToken);
}

/// <summary>What a register runs over: a company and a date range (muster roll), or a finalized pay run (wage register).</summary>
public sealed record RegisterQuery(Guid? CompanyId, DateOnly? From, DateOnly? To, Guid? PayRunId, string? Search);

/// <summary>The generic registers (slice S1.46a Build item 2, Q3): the neutral muster roll and wage register, columns chosen by a template, never an official layout.</summary>
public interface IRegisterService
{
    /// <summary>The register kinds with the columns a template may choose from (the wage register's component columns come from the company's pay components).</summary>
    Task<PeopleResult> CatalogueAsync(Guid? companyId, CancellationToken cancellationToken);

    Task<PeopleResult> RunAsync(Guid templateId, RegisterQuery query, int? limit, int? offset, CancellationToken cancellationToken);

    /// <summary>One page of a register kind with every catalogue column (the export engine picks its columns), as the person who asked, and the personal columns it showed unmasked; null when not allowed, unknown or (wage register) the run is not final.</summary>
    Task<(IReadOnlyList<JsonObject> Rows, int? Next, IReadOnlyList<string> Shown)?> ReadRowsAsync(string registerKind, RegisterQuery query, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>The column keys a register kind offers (the wage register adds one column per pay component of the company).</summary>
    Task<IReadOnlyList<string>> ColumnKeysAsync(string registerKind, Guid? companyId, CancellationToken cancellationToken);
}

/// <summary>The compliance risk dashboard (slice S1.75c item 8; FR-HRM-CPL-03): counts and the first people or filings in each risk category, read only.</summary>
public interface IComplianceRiskService
{
    /// <summary>The five categories of <see cref="ComplianceRiskRules"/> for the caller's scope, optionally one company. A category the caller may not read is answered as not available, never as zero.</summary>
    Task<PeopleResult> RiskAsync(Guid? companyId, int listed, CancellationToken cancellationToken);
}
