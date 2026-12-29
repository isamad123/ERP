using Erp.Kernel.Contracts.Identity;

namespace Erp.Hrm.Application.Leave;

/// <summary>What the leave pages and files call the quantities of the three leave tables, and the figures worked out from them (R-3202).</summary>
public static class LeaveNames
{
    /// <summary>What a balance is worked out from: the entries of the ledger, and the requests that wait.</summary>
    private static readonly string[] Balance = ["balance", "after", "lowest", "balanceAfter", "approvedAhead", "afterApproved", "returned"];

    public static PlainTable Requests { get; } = new("hrm.leave_requests")
    {
        WorkedOut = ["days"],
        Names = Names(("days", ["total", "pending", "dayHours", "taken", "unpaid", "used", .. Balance]), ("hours", ["total", "pending", "dayHours", "taken", "unpaid", "used", .. Balance])),
    };

    public static PlainTable Days { get; } = new("hrm.leave_request_days")
    {
        WorkedOut = ["quantity"],
        Names = Names(("quantity", ["total", "days", "hours", "pending", "taken", "unpaid", "used", "givenBack", "daysCancelledAsUsual", .. Balance])),
    };

    public static PlainTable Ledger { get; } = new("hrm.leave_ledger")
    {
        Names = Names(("quantity", ["totals", "balanceBefore", "givenBack", "automaticPosted", "automaticExpected", "expected", "posted", "added", "used", "adjusted", "removed", "taken", "unpaid", .. Balance])),
    };

    private static Dictionary<string, string[]> Names(params (string Column, string[] Shown)[] names) => names.ToDictionary(n => n.Column, n => n.Shown, StringComparer.Ordinal);
}
