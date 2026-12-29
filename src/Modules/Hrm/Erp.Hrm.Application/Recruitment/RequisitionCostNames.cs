using Erp.Hrm.Contracts.Recruitment;
using Erp.Kernel.Contracts.Identity;

namespace Erp.Hrm.Application.Recruitment;

/// <summary>What the costs of a requisition are called on their page and in the report and the file of the cost per hire (R-3199).</summary>
public static class RequisitionCostNames
{
    public static PlainTable Table { get; } = new("hrm.requisition_costs")
    {
        Names = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["amount"] = ["totalCost", "costPerHire"] },
        ReadWith = ("hrm.requisitions", [RecruitmentPermissions.RecruitmentReportsRead]),
    };
}
