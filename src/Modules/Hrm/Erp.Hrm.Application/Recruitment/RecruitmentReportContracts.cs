using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>The codes of the recruitment reports (slice S1.66d item 21; FR-HRM-REC-14, FR-HRM-RPT): each reads one view <c>hrm.rpt_rec_*</c>.</summary>
public static class RecruitmentReportCodes
{
    public const string TimeToFill = "time_to_fill";
    public const string TimeInStage = "time_in_stage";
    public const string Sources = "sources";
    public const string OfferAcceptance = "offer_acceptance";
    public const string PipelineConversion = "pipeline_conversion";
    public const string CostPerHire = "cost_per_hire";

    public static IReadOnlyList<string> All { get; } = [TimeToFill, TimeInStage, Sources, OfferAcceptance, PipelineConversion, CostPerHire];

    /// <summary>The export type of a report in the export centre.</summary>
    public static string ExportType(string code) => "hrm.rpt_rec_" + code;
}

/// <summary>The filters of a recruitment report; every report ignores the ones it has no use for (the dates apply to the approval date of time to fill and the month of an offer).</summary>
public sealed record RecruitmentReportQuery(Guid? CompanyId, Guid? UnitId, Guid? RequisitionId, DateOnly? From, DateOnly? To);

/// <summary>
/// The recruitment analytics (slice S1.66d item 21; FR-HRM-REC-14): time to fill, time in stage, source effectiveness, offer acceptance, pipeline conversion and cost per hire, read from
/// views that hold no personal column and scoped by the data scope of the requisition (company, unit, hiring manager). Rates and costs are exact decimals, shown as text.
/// </summary>
public interface IRecruitmentReportService
{
    /// <summary>The keys of the columns of a report, in answer order; null for an unknown code.</summary>
    IReadOnlyList<string>? ColumnsOf(string code);

    Task<PeopleResult> RunAsync(string code, RecruitmentReportQuery query, int? limit, int? offset, CancellationToken cancellationToken);

    Task<(IReadOnlyList<JsonObject> Rows, int? Next)?> ReadRowsAsync(string code, RecruitmentReportQuery query, int offset, int limit, CancellationToken cancellationToken);
}

/// <summary>One cost of hiring, typed by a person (slice S1.66d item 21): a kind the customer names, an amount in the company's own currency and the day it was incurred.</summary>
public sealed record RequisitionCostWrite(string? Kind, string? Amount, string? CurrencyCode, DateOnly? IncurredOn, string? Note);

/// <summary>The typed costs of a requisition, the only source of cost per hire (slice S1.66d item 21): no cost is read from anywhere else.</summary>
public interface IRequisitionCostService
{
    Task<PeopleResult> ListAsync(Guid requisitionId, CancellationToken cancellationToken);

    Task<PeopleResult> AddAsync(Guid requisitionId, RequisitionCostWrite write, CancellationToken cancellationToken);

    Task<PeopleResult> RemoveAsync(Guid requisitionId, Guid costId, CancellationToken cancellationToken);
}
