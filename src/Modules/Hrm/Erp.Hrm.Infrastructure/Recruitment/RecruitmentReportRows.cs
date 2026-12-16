using System.ComponentModel.DataAnnotations.Schema;

namespace Erp.Hrm.Infrastructure.Recruitment;

// The rows of the read-only recruitment views of slice S1.66d (rules.yaml hrm.rpt_rec_*). Each class mirrors the columns of one view by name. None has a member that names or locates a person
// or holds a salary amount (a unit test reads the classes); the hiring manager's employment id is the scope locator of the requisition, never shown in an answer.

internal sealed class TimeToFillRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("requisition_no")] public string RequisitionNo { get; set; } = string.Empty;
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("job_title")] public string JobTitle { get; set; } = string.Empty;
    [Column("headcount")] public int Headcount { get; set; }
    [Column("status")] public string Status { get; set; } = string.Empty;
    [Column("approved_at")] public DateTimeOffset ApprovedAt { get; set; }
    [Column("first_hire_at")] public DateTimeOffset? FirstHireAt { get; set; }
    [Column("last_hire_at")] public DateTimeOffset? LastHireAt { get; set; }
    [Column("hires")] public long Hires { get; set; }
    [Column("days_to_first_hire")] public decimal? DaysToFirstHire { get; set; }
    [Column("days_to_fill")] public decimal? DaysToFill { get; set; }
}

internal sealed class StageTimeRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("stage_id")] public Guid StageId { get; set; }
    [Column("stage_code")] public string StageCode { get; set; } = string.Empty;
    [Column("sort_order")] public int SortOrder { get; set; }
    [Column("stays")] public long Stays { get; set; }
    [Column("finished")] public long Finished { get; set; }
    [Column("avg_days")] public decimal? AvgDays { get; set; }
    [Column("max_days")] public decimal? MaxDays { get; set; }
}

internal sealed class SourceRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("source")] public string Source { get; set; } = string.Empty;
    [Column("applications")] public long Applications { get; set; }
    [Column("rejected")] public long Rejected { get; set; }
    [Column("withdrawn")] public long Withdrawn { get; set; }
    [Column("offered")] public long Offered { get; set; }
    [Column("hired")] public long Hired { get; set; }
}

internal sealed class OfferMonthRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("month")] public DateOnly Month { get; set; }
    [Column("sent")] public long Sent { get; set; }
    [Column("accepted")] public long Accepted { get; set; }
    [Column("declined")] public long Declined { get; set; }
    [Column("expired")] public long Expired { get; set; }
    [Column("withdrawn")] public long Withdrawn { get; set; }
}

internal sealed class PipelineStageRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("stage_id")] public Guid StageId { get; set; }
    [Column("stage_code")] public string StageCode { get; set; } = string.Empty;
    [Column("sort_order")] public int SortOrder { get; set; }
    [Column("reached")] public long Reached { get; set; }
    [Column("advanced")] public long Advanced { get; set; }
    [Column("rejected")] public long Rejected { get; set; }
}

internal sealed class CostPerHireRow : IScopedRow
{
    [Column("requisition_id")] public Guid RequisitionId { get; set; }
    [Column("requisition_no")] public string RequisitionNo { get; set; } = string.Empty;
    [Column("company_id")] public Guid CompanyId { get; set; }
    [Column("org_unit_id")] public Guid? OrgUnitId { get; set; }
    [Column("hiring_manager_employment_id")] public Guid? HiringManagerEmploymentId { get; set; }
    [Column("job_title")] public string JobTitle { get; set; } = string.Empty;
    [Column("currency_code")] public string CurrencyCode { get; set; } = string.Empty;
    [Column("total_cost")] public decimal TotalCost { get; set; }
    [Column("cost_lines")] public long CostLines { get; set; }
    [Column("hires")] public long Hires { get; set; }
}
