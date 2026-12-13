using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Payroll;

/// <summary>Body of <c>POST /api/hrm/parallel-runs</c>: the pay run to compare, the customer's name for the legacy period and, optionally, the tolerance (it must be chosen before the comparison is worked out).</summary>
public sealed record ParallelRunRequest(Guid? PayRunId, string? LegacyLabel, decimal? ToleranceAmount, decimal? TolerancePercent);

/// <summary>Body of <c>PUT /api/hrm/parallel-runs/{id}/tolerance</c>: both numbers (no default).</summary>
public sealed record ParallelToleranceRequest(decimal? Amount, decimal? Percent);

/// <summary>
/// The legacy file and how to read it (<c>POST /api/hrm/parallel-runs/{id}/import</c>, multipart): the header of the column that holds the employee key, the component code and the amount
/// (and optionally the currency), the delimiter and sheet; <see cref="Preview"/> reads and checks without storing anything.
/// </summary>
public sealed record ParallelImportRequest(byte[] Content, string FileName, JsonObject? Mapping, bool Preview);

/// <summary>Body of <c>POST /api/hrm/parallel-runs/{id}/accept</c>: the differences and the reason they are accepted (for example "legacy error").</summary>
public sealed record ParallelAcceptRequest(IReadOnlyList<Guid>? DifferenceIds, string? Reason, bool? Accepted);

/// <summary>Body of <c>POST /api/hrm/parallel-runs/{id}/assign</c>: who looks at the differences and a comment (either may be given).</summary>
public sealed record ParallelAssignRequest(IReadOnlyList<Guid>? DifferenceIds, Guid? AssignedTo, string? Comment);

/// <summary>Body of <c>POST /api/hrm/parallel-mappings</c>: one mapping from a date (it ends the one in force for the same code from that date). The target is an id, or a pay component code (<c>net</c> for net pay) or an employee number.</summary>
public sealed record ParallelMappingRequest(Guid? CompanyId, string? Kind, string? LegacyCode, Guid? ComponentId, Guid? EmploymentId, bool? IsNet, DateOnly? ValidFrom, string? Target = null);

/// <summary>A filter of the differences list.</summary>
public sealed record ParallelDifferenceFilter(string? Class, bool? Accepted, Guid? EmploymentId, Guid? ComponentId, bool? Unexplained, int? Offset, int? Limit);

/// <summary>
/// The parallel-run comparison (slice S1.62a; FR-HRM-PAY-35, FR-XM-32, GHR-06): read-only over the pay run, never over results writing. The run's results are read through
/// <c>IPayRunService.ResultsAsync</c> so permission, data scope and the salary class apply; a comparison is worked out only when the caller sees every result of the run.
/// </summary>
public interface IParallelRunService
{
    Task<PeopleResult> ListAsync(Guid companyId, CancellationToken cancellationToken);

    Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> CreateAsync(ParallelRunRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> SetToleranceAsync(Guid id, ParallelToleranceRequest request, CancellationToken cancellationToken);

    /// <summary>Reads the legacy file; a preview stores nothing, a commit stores the lines (a new version when the comparison already had an import) and keeps the file.</summary>
    Task<PeopleResult> ImportAsync(Guid id, ParallelImportRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> CompareAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> DifferencesAsync(Guid id, ParallelDifferenceFilter filter, CancellationToken cancellationToken);

    Task<PeopleResult> AcceptAsync(Guid id, ParallelAcceptRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> AssignAsync(Guid id, ParallelAssignRequest request, CancellationToken cancellationToken);

    /// <summary>The tolerance report: the head, the list by class, by component and by unit, and the unexplained list.</summary>
    Task<PeopleResult> ReportAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The rows of the differences export (export type <c>hrm.rpt_parallel_differences</c>): every difference of the current comparison the caller may see, amounts only with the salary class; null when the caller may not read the comparison.</summary>
    Task<IReadOnlyList<System.Text.Json.Nodes.JsonObject>?> ExportRowsAsync(Guid id, CancellationToken cancellationToken);

    Task<PeopleResult> RequestSignoffAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>The customer's mappings of legacy component codes and employee keys (effective-dated, no guessing).</summary>
public interface IParallelMappingService
{
    Task<PeopleResult> ListAsync(Guid companyId, string? kind, CancellationToken cancellationToken);

    Task<PeopleResult> SetAsync(ParallelMappingRequest request, CancellationToken cancellationToken);

    Task<PeopleResult> EndAsync(Guid id, DateOnly? validTo, CancellationToken cancellationToken);

    /// <summary>Several mappings from a CSV or Excel file (columns kind, legacy_code, target, from); all or none.</summary>
    Task<PeopleResult> ImportAsync(Guid companyId, byte[] content, string fileName, bool preview, CancellationToken cancellationToken);
}

/// <summary>The facts the cause hints are drawn from (R-653), read from the module's own tables for the employees of a comparison; never an amount of pay.</summary>
public interface IParallelFacts
{
    Task<IReadOnlyDictionary<Guid, ParallelFacts>> ReadAsync(Guid payRunId, Guid companyId, DateOnly periodStart, DateOnly periodEnd, IReadOnlyCollection<Guid> employmentIds, CancellationToken cancellationToken);
}
