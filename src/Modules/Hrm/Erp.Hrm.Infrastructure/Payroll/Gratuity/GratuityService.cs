using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Gratuity;

/// <summary>
/// The gratuity figure for HR (slice S1.37 Build item 9: "gratuity as of today on the employee's payroll section for HR with permission"; item 10: the same figure with a
/// named policy version, the impact preview of a new version). <c>GET /api/hrm/employments/{id}/gratuity?asOf=&amp;policyVersionId=</c>: permission
/// <c>hrm.pay.gratuity.read</c>, the employment under the caller's data scope of <c>hrm.employments</c> read (not found otherwise), a named version also needs
/// <c>hrm.policies.read</c>; the amount, the wage and the steps (which hold amounts) only with the salary class of the employee's own compensation row
/// (<c>hrm.compensation_assignments</c> read in the caller's data scope with <c>gross_amount</c> readable; the row in force on the last day of service, else the latest; GHR-06), and that answer is recorded in
/// the access log before it leaves (FR-KRN-AUD-02). The date defaults to the company's today. Reads only.
/// </summary>
internal sealed class GratuityService(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier,
    IGratuityCalculator calculator) : IGratuityService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> AmountAsync(Guid employmentId, DateOnly? asOf, Guid? policyVersionId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(GratuityPermissions.Read, ct).ConfigureAwait(false)
            || (policyVersionId is not null && !await permissions.HasPermissionAsync(PolicyPermissions.Read, ct).ConfigureAwait(false)))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, GratuityPermissions.Read, Source, ct).ConfigureAwait(false)) // the right for this person (S1.84b, R-2297)
        {
            return PeopleResult.NotFound;
        }

        if (policyVersionId is { } version && !await (from v in db.Set<PolicyVersion>().AsNoTracking()
                                                       join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                                                       where v.Id == version && p.CompanyId == employment.CompanyId && p.PolicyType == GratuityPolicy.PolicyType
                                                       select v.Id).AnyAsync(ct).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["policyVersionId"] = [GratuityCalculation.VersionUnknown] });
        }

        var day = asOf ?? await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var amount = await calculator.AmountAsync(new GratuityRequest(employment.Id, day, policyVersionId), ct).ConfigureAwait(false);
        if (amount is null)
        {
            return PeopleResult.NotFound;
        }

        // GHR-06 (review S1.37b finding 3): the salary class of the employee's own compensation row, under the caller's data scope of that table: the row in force on the
        // last day of service, else the latest one; without a readable row no amount is shown.
        var serviceEnd = amount.ServiceEnd ?? day;
        var compensation = await db.Set<CompensationAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= serviceEnd && (a.ValidTo == null || a.ValidTo > serviceEnd)).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false)
            ?? await CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()).Where(a => a.EmploymentId == employment.Id).OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var salary = false;
        if (compensation is not null && await scope.AllowsActionAsync(compensation, CompensationAssignmentAccess.Scope, GratuityPermissions.Read, Source, ct).ConfigureAwait(false))
        {
            var plan = await fields.PlanAsync(CompensationAssignmentAccess.Fields, CompensationAssignmentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
            salary = (await plan.ResolveAsync([compensation], Source, ct).ConfigureAwait(false))[0].Of("gross_amount") >= FieldAccessLevel.ReadOnly;
        }
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["employmentId"] = employment.Id,
            ["employeeNo"] = employment.EmployeeNo,
            ["asOf"] = amount.AsOf,
            ["serviceStart"] = amount.ServiceStart,
            ["serviceEnd"] = amount.ServiceEnd,
            ["separationKind"] = amount.SeparationKind,
            ["status"] = amount.Status,
            ["reasonKey"] = amount.ReasonKey,
            ["policyCode"] = amount.PolicyCode,
            ["policyVersionId"] = amount.PolicyVersionId,
            ["preview"] = policyVersionId is not null,
            ["serviceYears"] = amount.ServiceYears,
            ["serviceMonths"] = amount.ServiceMonths,
            ["serviceDays"] = amount.ServiceDays,
            ["countedYears"] = amount.CountedYears,
            ["currencyCode"] = amount.CurrencyCode,
            ["amountsShown"] = salary,
        };
        if (salary)
        {
            body["amount"] = amount.Amount;
            body["wage"] = amount.Wage;
            body["steps"] = amount.Steps;
            await accessLog.RecordAsync("hrm.employments", employment.Id, ["gratuity.amount", "gratuity.wage"], "view", 1, ct).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }
}
