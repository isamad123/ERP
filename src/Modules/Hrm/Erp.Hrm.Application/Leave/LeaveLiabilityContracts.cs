using Erp.Hrm.Application.People;

namespace Erp.Hrm.Application.Leave;

/// <summary>
/// The value of unused leave (R-199, R-502; slice "leave liability value"): the people of the leave balance summary under the same filters and data scope, each valued by the
/// settlement's own leave encashment rule (<c>final_settlement</c> policy, leave formula over <c>$units</c> and <c>$wage</c>) on the balance the leave policy lets be paid out.
/// Anyone who cannot be valued (no leave policy names the type, no pay rule, no wage) is counted and listed with the reason, never as zero. Amounts need the salary class of
/// each person's compensation and are access-logged; without it units and counts still show. A read-only service: nothing is posted and no liability accrual is made.
/// </summary>
public interface ILeaveLiabilityService
{
    /// <summary>One page of people (items) and the summary over every person in the filter; needs <c>hrm.leave_reports.read</c>.</summary>
    Task<PeopleResult> RunAsync(LeaveReportQuery query, int? limit, int? offset, CancellationToken cancellationToken);
}

/// <summary>The code the leave liability list goes by in a drill-down address (not an exportable report of the catalogue).</summary>
public static class LeaveLiabilityReport
{
    public const string Code = "leave_liability";
}
