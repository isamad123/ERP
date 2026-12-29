using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Leave;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compliance;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// The leave work HR starts by hand for one company (CR-230, R-3231): the preview of a leave year-end, the grants and accruals due, and the expiry of leave past its date. These are the jobs of the
/// job centre, which asks for rights in the whole installation; here the person's own leave right for the company is asked, the same one the job names as its <c>request_permission</c>, so no role
/// needs more. Each job works by the policy for everybody of the company: nothing in the call can name a person or a figure.
/// </summary>
internal sealed class LeaveRunService(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, ICallerAccess caller, IJobRequests jobs, IHeldChanges held) : ILeaveRunService
{
    public const string YearRequired = "errors.hrm.leave.year_end.year_required";
    public const string AlreadyApplied = "errors.hrm.leave.year_end.already_applied";
    public const string KindUnknown = "errors.hrm.leave.run.kind";
    public const int FirstYear = 2000;
    public const int LastYear = 2200;

    /// <summary>What HR may start beside the year-end, by the word of the request.</summary>
    private static readonly Dictionary<string, string> Postings = new(StringComparer.Ordinal) { ["grants"] = LeaveAccrualJob.JobCode, ["expiry"] = LeaveExpiryJob.JobCode };

    public async Task<PeopleResult> PrepareYearEndAsync(LeaveYearEndPrepare input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await RefusedAsync(LeavePermissions.YearEndConfirm, input.CompanyId, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (input.LeaveYear is not ({ } year and >= FirstYear and <= LastYear))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["leaveYear"] = [YearRequired] });
        }

        var company = input.CompanyId!.Value;
        if (await db.Set<LeaveYearEndRun>().AsNoTracking().AnyAsync(r => r.CompanyId == company && r.LeaveYear == year && r.Status == "applied", cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyApplied);
        }

        if (await LeaveYearEndPlanner.ConfirmationWaitsAsync(db, held, company, year, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(LeaveYearEndService.AlreadyHeld); // a new preview would replace the one somebody is asked to approve (R-3435)
        }

        return await QueueAsync(LeaveYearEndJob.JobCode, company, new Dictionary<string, object?> { ["leave_year"] = year }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> PostDueAsync(LeavePostingsStart input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (await RefusedAsync(LeavePermissions.LedgerPost, input.CompanyId, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return Postings.TryGetValue(input.Kind ?? string.Empty, out var job)
            ? await QueueAsync(job, input.CompanyId!.Value, [], cancellationToken).ConfigureAwait(false)
            : PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [KindUnknown] });
    }

    public Task<PeopleResult> PreparationAsync(Guid jobRunId, CancellationToken cancellationToken) =>
        StateAsync(jobRunId, LeavePermissions.YearEndConfirm, [LeaveYearEndJob.JobCode], cancellationToken);

    public Task<PeopleResult> PostingsAsync(Guid jobRunId, CancellationToken cancellationToken) =>
        StateAsync(jobRunId, LeavePermissions.LedgerPost, Postings.Values, cancellationToken);

    /// <summary>The right for this very company, and the company must be the customer's own; a company outside it does not exist for the caller.</summary>
    private async Task<PeopleResult?> RefusedAsync(string permission, Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [People.PersonService.Required] });
        }

        return await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false) && await ComplianceCompanies.ExistsAsync(db, company, ct).ConfigureAwait(false) ? null : PeopleResult.NotFound;
    }

    /// <summary>Why a run failed, as a text key; anything else a run may have noted is for the job centre (R-3436).</summary>
    private static string? ErrorKey(string? error) =>
        error?.Split(':', 2)[0] is { } key && key.StartsWith("errors.", StringComparison.Ordinal) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_') ? key : null;

    private async Task<PeopleResult> QueueAsync(string code, Guid company, Dictionary<string, object?> parameters, CancellationToken ct)
    {
        var id = await jobs.QueueAsync(new JobRequest(code, company, JsonSerializer.SerializeToElement(parameters), actor.UserId), null, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Pending, Body: new { companyId = company, jobRunId = id });
    }

    /// <summary>Where a started run stands. Only a run of these jobs for one company the caller's right covers is shown; a run of the whole customer belongs to the job centre.</summary>
    private async Task<PeopleResult> StateAsync(Guid jobRunId, string permission, IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var run = (await jobs.StatesAsync([jobRunId], ct).ConfigureAwait(false)).FirstOrDefault(r => codes.Contains(r.Code));
        return run?.CompanyId is { } company && await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false)
            ? new PeopleResult(PeopleOutcome.Done, Body: new { jobRunId = run.Id, companyId = company, status = run.Status, progressPct = run.ProgressPct, finishedAt = run.FinishedAt, error = ErrorKey(run.Error) })
            : PeopleResult.NotFound;
    }
}
