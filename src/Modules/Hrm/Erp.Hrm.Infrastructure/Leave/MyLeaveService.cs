using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// The person's own leave for the phone (slice S1.68b Build items 8 and 10, R-1070; FR-HRM-MOB-50, MOB-52, LVE-01 to -06, MUX-09). Read only and in one answer per screen:
/// each leave type of the company with the balance of the leave year in force today (the ledger's own sum, as the web's balances), what waits for a decision, the open lots about
/// to expire (<see cref="LeaveLots"/>, the engine the expiry job and the request check use), the policy in force, and the year's holidays (<see cref="IHolidayService"/>).
/// The employment is the caller's own (<c>user_ref</c> is the token's user), inside the read scope of leave requests; another person's is "not found". It decides nothing:
/// whether leave may be taken is the S1.32b preview and submit.
/// </summary>
internal sealed class MyLeaveService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    EmploymentApplier applier,
    LeavePolicyReader policies,
    LeaveYearSetting years,
    IHolidayService holidays) : IMyLeaveService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> SummaryAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LeavePermissions.LedgerRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (e, failure) = await OwnAsync(employmentId, "read", cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return failure!;
        }

        var today = await applier.TodayAsync(e.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == e.CompanyId && !t.IsDeleted).OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var everUsed = (await db.Set<LeaveLedger>().AsNoTracking().Where(x => x.EmploymentId == e.Id).Select(x => x.LeaveTypeId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var policy = await policies.AtAsync(e.Id, today, cancellationToken).ConfigureAwait(false);
        var gender = await db.Set<Person>().AsNoTracking().Where(p => p.Id == e.PersonId).Select(p => p.Gender).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var canSeeRequests = await permissions.HasPermissionAsync(LeavePermissions.RequestsRead, cancellationToken).ConfigureAwait(false);

        var balances = new List<object>();
        foreach (var type in types)
        {
            if (!everUsed.Contains(type.Id) && (!type.IsActive || policy?.IsFor(type.Code, gender) == false))
            {
                continue;
            }

            var rules = policy?.For(type.Code);
            var year = await years.YearAsync(e.CompanyId, rules, today, cancellationToken).ConfigureAwait(false);
            var lines = await LeaveBalances.LinesAsync(db, e.Id, type.Id, year.Year, cancellationToken).ConfigureAwait(false);
            var made = lines.Where(l => l.Date <= today).ToList();
            // Lots still open today: the projection runs to today, so a lot whose last day has passed is already closed; those that expire later in the leave year are "about to expire".
            var projection = LeaveLots.Project(made, today);
            var inHours = type.Counting == "hours";
            decimal pending = 0m;
            int waiting = 0;
            if (canSeeRequests)
            {
                var rows = await db.Set<LeaveRequest>().AsNoTracking()
                    .Where(r => r.EmploymentId == e.Id && r.LeaveTypeId == type.Id && r.Status == "submitted" && r.StartDate >= year.Start && r.StartDate <= year.End)
                    .Select(r => new { r.Days, r.Hours }).ToListAsync(cancellationToken).ConfigureAwait(false);
                waiting = rows.Count;
                pending = rows.Sum(r => inHours ? r.Hours ?? 0m : r.Days);
            }

            var match = rules is null ? null : policy!.Resolution.Policy;
            var balance = made.Sum(l => l.Quantity);
            var ahead = LeaveAhead.Of(lines.Select(l => (l.Date, l.Kind, l.Quantity)), today);
            balances.Add(new
            {
                leaveTypeId = type.Id,
                code = type.Code,
                name = type.NameI18n.RootElement.Clone(),
                unit = type.Unit,
                counting = type.Counting,
                isPaid = type.IsPaid,
                requiresDocument = type.RequiresDocument,
                leaveYear = year.Year,
                yearStart = year.Start,
                yearEnd = year.End,
                balance,
                approvedAhead = ahead,
                afterApproved = balance - ahead,
                pending = canSeeRequests ? pending : (decimal?)null,
                pendingRequests = canSeeRequests ? waiting : (int?)null,
                negativeLimit = rules?.NegativeAllowance ?? 0m,
                expiring = projection.Open.Where(o => o.Remaining > 0m && o.ExpiresOn <= year.End).OrderBy(o => o.ExpiresOn).Select(o => new { quantity = o.Remaining, expiresOn = o.ExpiresOn, kind = o.Kind }).ToList(),
                policy = match is null ? null : new { code = match.PolicyCode, version = match.Version, model = rules!.Entitlement.Model },
                noPolicy = rules is null ? new { reason = policy?.NoPolicyReason(type.Code) ?? "no_employment", message = LeaveLedgerService.NoPolicy } : null,
            });
        }

        // The year's holidays are the employment's own calendar (the web's list); null when the caller may not read them.
        var holidayList = await holidays.ForEmploymentAsync(e.Id, today.Year, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = e.Id,
            companyId = e.CompanyId,
            employeeNo = e.EmployeeNo,
            today,
            balances,
            holidays = holidayList.Outcome == PeopleOutcome.Done ? holidayList.Body : null,
        });
    }

    public async Task<PeopleResult> RequestsAsync(MyLeaveRequestsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(LeavePermissions.RequestsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (!MyLeaveRules.KnownStatus(query.Status))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = [MyLeaveRules.StatusInvalid] });
        }

        if (!MyLeaveRules.RangeOk(query.From, query.To))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["from"] = [MyLeaveRules.RangeInvalid] });
        }

        var (e, failure) = await OwnAsync(query.EmploymentId, "read", cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return failure!;
        }

        var today = await applier.TodayAsync(e.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var rows = db.Set<LeaveRequest>().AsNoTracking().Where(r => r.EmploymentId == e.Id);
        if (query.Status is { } status)
        {
            rows = rows.Where(r => r.Status == status);
        }

        if (query.LeaveTypeId is { } typeId)
        {
            rows = rows.Where(r => r.LeaveTypeId == typeId);
        }

        // A request overlaps the range when it starts on or before its end and ends on or after its start.
        if (query.From is { } from)
        {
            rows = rows.Where(r => r.EndDate >= from);
        }

        if (query.To is { } to)
        {
            rows = rows.Where(r => r.StartDate <= to);
        }

        rows = await scope.ApplyAsync(rows, LeaveRequestAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var limit = MyLeaveRules.Limit(query.Limit);
        var offset = MyLeaveRules.Offset(query.Offset);
        var page = await rows.OrderByDescending(r => r.StartDate).ThenByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Skip(offset).Take(limit)
            .Join(db.Set<LeaveType>().AsNoTracking(), r => r.LeaveTypeId, t => t.Id, (r, t) => new { r, t }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = page.Select(x => new
        {
            id = x.r.Id,
            requestNo = x.r.RequestNo,
            leaveTypeId = x.t.Id,
            leaveTypeCode = x.t.Code,
            leaveTypeName = x.t.NameI18n.RootElement.Clone(),
            unit = x.t.Unit,
            status = x.r.Status,
            chip = MyLeaveRules.Chip(x.r.Status),
            startDate = x.r.StartDate,
            endDate = x.r.EndDate,
            startPart = x.r.StartPart,
            endPart = x.r.EndPart,
            days = x.r.Days,
            hours = x.r.Hours,
            reason = x.r.Reason,
            files = x.r.FileIds.Length,
            modifiesRequestId = x.r.ModifiesRequestId,
            workflowInstanceId = x.r.WorkflowInstanceId,
            actions = MyLeaveRules.Actions(x.r.Status, x.r.StartDate, today, x.r.WorkflowInstanceId is not null),
            updatedAt = x.r.UpdatedAt,
            rowVersion = x.r.RowVersion,
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = e.Id, companyId = e.CompanyId, total, limit, offset, items });
    }

    /// <summary>The caller's own employment: the one named (any of their own), else their current one, the primary first (as the portal, S1.26a).</summary>
    private async Task<(Employment? Employment, PeopleResult? Failure)> OwnAsync(Guid? employmentId, string action, CancellationToken ct)
    {
        var user = actor.UserId;
        var query = db.Set<Employment>().AsNoTracking().Where(x => x.UserRef == user);
        query = employmentId is { } id && id != Guid.Empty ? query.Where(x => x.Id == id) : query.Where(x => CurrentStatuses.Contains(x.Status));
        var own = await query.OrderByDescending(x => x.IsPrimary).ThenBy(x => x.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (own is null || !await scope.AllowsAsync(new LeaveRequest { CompanyId = own.CompanyId, EmploymentId = own.Id }, LeaveRequestAccess.Scope, action, Source, ct).ConfigureAwait(false))
        {
            return (null, new PeopleResult(PeopleOutcome.NotFound, SelfServiceErrors.NoEmployment));
        }

        return (own, null);
    }
}
