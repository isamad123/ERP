using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Benefit premiums as payroll inputs (slice S1.44a Build item 3, FR-HRM-CMP-05, FR-HRM-PAY-07; CR-100 S1.44a detail f): the employee's premium of each enrolment in force on the last day of the run's
/// pay period, as an amount of the plan's employee premium component (a deduction component). Only a regular run takes premiums (off-cycle runs pay only their own inputs; a final settlement
/// is S1.43's). The premium is entered per pay period; there is no proration and no rate here (R-187). The employer's share is informational (no input is made for it). The answer depends only on
/// stored data (FR-HRM-PAY-31); nothing is marked used, because an enrolment is not consumed by a run.
/// </summary>
internal sealed class BenefitPremiumInputProvider(HrmDbContext db) : IPayInputProvider
{
    public const string ProviderCode = "benefits";
    public const string Source = "hrm.benefit_enrollments";

    public string Code => ProviderCode;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RunKind != PayRunKinds.Regular)
        {
            return [];
        }

        var ids = request.EmploymentIds.ToList();
        var end = request.PeriodEnd;
        var rows = await (from e in db.Set<BenefitEnrollment>().AsNoTracking()
                          join p in db.Set<BenefitPlan>().AsNoTracking() on e.PlanId equals p.Id
                          where ids.Contains(e.EmploymentId) && p.IsActive && !p.IsDeleted && p.EmployeePremiumComponentId != null && e.EmployeePremium != null && e.EmployeePremium > 0m
                                && e.ValidFrom <= end && (e.ValidTo == null || e.ValidTo > end)
                          orderby e.Id
                          select new { e.Id, e.EmploymentId, e.ValidFrom, e.ValidTo, Component = p.EmployeePremiumComponentId!.Value, Premium = e.EmployeePremium!.Value }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Where(r => BenefitRules.PremiumDue(r.ValidFrom, r.ValidTo, end)).Select(r => new PayInputItem(r.EmploymentId, ProviderCode, Source, r.Id, ComponentId: r.Component, Amount: r.Premium))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;
}
