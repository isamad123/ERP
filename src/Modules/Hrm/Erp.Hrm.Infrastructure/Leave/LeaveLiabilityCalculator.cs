using System.Globalization;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Leave;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Compensation;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Settlements;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Leave;

/// <summary>
/// The leave liability of one person on one date, the <c>leave_encashment</c> kind of the S1.44b accrual (slice S1.73b; FR-HRM-LVE-13, R-1270). The days are the leave ledger's balances
/// up to the date (ledger entries are only added, so a past date gives the balance of that day; the days a year end carries
/// into the next day still count on the last day, R-2147), the payable part is what the leave policy lets be paid out
/// (<see cref="LeaveEncashmentRules"/>) and the value is the S1.43 leave formula over the <c>final_settlement</c> policy's wage (<see cref="LeaveValuation"/>): the same one rule as the settlement and
/// the leave liability page, never a second formula. Days and value are kept on the accrual row (the <c>basis</c> detail names every type's balance and payable units); the accrual job
/// publishes the period's movement through the S1.44b event <c>hrm.liability.accrued</c>, which the journal consumer turns into an accounting event when the customer exports journals (D-43: no ledger,
/// no Finance call). A person nobody can value (no leave policy for a type, no pay rule, no wage) is reported with the reason, never accrued as zero.
/// </summary>
internal sealed class LeaveLiabilityCalculator(HrmDbContext db, IServiceProvider services) : ILiabilityCalculator
{
    public string Kind => LiabilityRules.KindLeaveEncashment;

    public async Task<LiabilityFigure> CalculateAsync(Guid employmentId, DateOnly asOf, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var nextDay = asOf.AddDays(1);
        var balances = await (from l in db.Set<LeaveLedger>().AsNoTracking()
                              join t in db.Set<LeaveType>().AsNoTracking() on l.LeaveTypeId equals t.Id
                              where l.EmploymentId == employmentId
                                    && ((l.EntryDate <= asOf && (l.ReversesEntryId == null || !db.Set<LeaveLedger>().Any(x => x.Id == l.ReversesEntryId && x.EntryDate > asOf))) // R-3430: LeaveReversals
                                        // R-2147: on the leave year's last day the days carried over are still owed: the year end takes them out on this day and enters them on the next.
                                        || (l.EntryDate == nextDay && l.Kind == "carry_forward" && l.Quantity > 0m && l.SourceType == LeaveYearEndPosting.Source
                                            && !db.Set<LeaveLedger>().Any(x => x.ReversesEntryId == l.Id)))
                              group l by new { l.LeaveTypeId, t.Code, t.Unit, l.LeaveYear } into g
                              select new { g.Key.LeaveTypeId, g.Key.Code, g.Key.Unit, g.Key.LeaveYear, Quantity = g.Sum(x => x.Quantity) })
            .ToListAsync(ct).ConfigureAwait(false);
        var resolver = PolicyResolver.For(db, services);
        var policies = new LeavePolicyReader(resolver);
        var facts = new SettlementFacts(db, resolver);
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        var on = asOf;
        if (employment?.SeparationDate is { } left && left <= asOf)
        {
            // A person who has left is owed what the final settlement pays: the same rule (LeaverLeave).
            var types = await db.Set<LeaveType>().AsNoTracking().Where(t => t.CompanyId == employment.CompanyId && !t.IsDeleted).OrderBy(t => t.Code).ToListAsync(ct).ConfigureAwait(false);
            var owed = await LeaverPayouts.ForAsync(db, policies, new LeaveYearSetting(services.GetRequiredService<ISettings>()), employment, types, on = left, ct).ConfigureAwait(false);
            if (!owed.Any(p => p.WaitsForYearEnd))
            {
                return await ValueAsync([.. owed.Where(p => p.Balance > 0m)], [.. owed.Where(p => p.Undecided).Select(p => p.LeaveTypeCode)]).ConfigureAwait(false);
            }

            // The settlement waits for the year end of an earlier leave year: until then its days count as anybody's do, by the policies of the last working day.
        }

        var leave = await policies.AtAsync(employmentId, on, ct).ConfigureAwait(false);
        var payouts = new List<Erp.Hrm.Application.Payroll.LeavePayout>();
        var noPolicy = new List<string>();
        foreach (var b in balances.Where(b => b.Quantity > 0m).OrderBy(b => b.Code, StringComparer.Ordinal).ThenBy(b => b.LeaveYear))
        {
            var decision = LeaveEncashmentRules.Decide(leave?.For(b.Code), b.Quantity);
            if (decision.Case == EncashmentCase.NoRule)
            {
                noPolicy.Add(b.Code);
            }

            payouts.Add(new Erp.Hrm.Application.Payroll.LeavePayout(b.LeaveTypeId, b.Code, b.Unit, b.LeaveYear, b.Quantity, decision.Units, decision.Why));
        }

        return await ValueAsync(payouts, noPolicy).ConfigureAwait(false);

        async Task<LiabilityFigure> ValueAsync(IReadOnlyList<Erp.Hrm.Application.Payroll.LeavePayout> payouts, IReadOnlyCollection<string> noPolicy)
        {
            var detail = Detail(payouts);
            var policy = await facts.PolicyAsync(employmentId, on, ct).ConfigureAwait(false);
            var (currency, parts) = payouts.Any(p => p.Units > 0m) ? await facts.WageAsync(employmentId, on, ct).ConfigureAwait(false) : (null, []);
            var other = await Payroll.Engine.PeriodRates.OtherCurrencyAsync(db, employmentId, on, currency, ct).ConfigureAwait(false) is not null; // read only when something is payable
            var value = LeaveValuation.Value(new Erp.Hrm.Application.Payroll.LeaveEncashmentFrozen(policy.Code, policy.VersionId, policy.Rule, policy.Problem, payouts, null, currency, parts), noPolicy, other);
            return value.Status switch
            {
                LeaveEmployeeValue.Valued => new LiabilityFigure("calculated", value.Amount ?? 0m, value.CurrencyCode, null, detail),
                LeaveEmployeeValue.NotPayable => new LiabilityFigure("not_entitled", 0m, value.CurrencyCode ?? currency, value.ReasonKey, detail),
                _ => new LiabilityFigure("rule_missing", null, value.CurrencyCode, value.ReasonKey ?? LiabilityService.RuleNotConfigured, detail),
            };
        }
    }

    /// <summary>"annual 2026: balance 12.5 payable 10 days" per type and year, at most 20 entries (the days of the liability, LVE-13).</summary>
    public static string Detail(IReadOnlyList<Erp.Hrm.Application.Payroll.LeavePayout> payouts) =>
        payouts.Count == 0
            ? "no balance"
            : string.Join("; ", payouts.Take(20).Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.LeaveTypeCode} {p.LeaveYear}: balance {p.Balance:0.####} payable {p.Units:0.####} {p.Unit}")));
}
