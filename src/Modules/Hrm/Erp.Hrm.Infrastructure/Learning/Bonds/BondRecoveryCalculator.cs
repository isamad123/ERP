using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Bonds;

/// <summary>
/// The training bond line of the final settlement (slice S1.50b Build item 7; FR-HRM-LND-06, FR-XM-29; the contract of S1.43, code <c>bond_recovery</c>): the leaver's active
/// bonds whose obligation runs past the last working day, each recovered by its own rule (<see cref="BondRules"/>: <c>full</c> or <c>pro_rata</c> by whole months not served),
/// as one line whose amount is the sum. A leaver without such a bond gets no line. The line is paid through the <c>final_settlement</c> policy's
/// <c>components.bond_recovery</c> (a deduction component); without it the settlement says "incomplete" (the line, never zero). All bonds of one line must share a currency.
/// A bond waived or recovered earlier is not active and never appears. Amounts are salary-class data: no access check here (in-process), the settlement's own screens apply it.
/// </summary>
internal sealed class BondRecoveryCalculator(HrmDbContext db) : ISettlementCalculator
{
    public string Code => BondWaiverFlow.SettlementCode;

    public async Task<SettlementLineOutcome?> CalculateAsync(SettlementCalculationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var bonds = await ActiveAsync(db, request.EmploymentId, request.LastWorkingDay, ct).ConfigureAwait(false);
        if (bonds.Count == 0)
        {
            return null;
        }

        var steps = new List<string>();
        var currencies = bonds.Select(b => b.CurrencyCode).Distinct(StringComparer.Ordinal).ToList();
        if (currencies.Count > 1)
        {
            steps.Add("bonds in different currencies cannot be added into one line");
            return new SettlementLineOutcome(Code, SettlementLineOutcome.Incomplete, null, null, BondRules.CurrenciesDiffer, null, null, steps);
        }

        var total = 0m;
        foreach (var bond in bonds)
        {
            var recovery = BondRules.Recover(BondService.Terms(bond), request.LastWorkingDay);
            total += recovery.Amount;
            steps.AddRange(recovery.Steps);
        }

        steps.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"bond recovery {total} {currencies[0]}"));
        return total > 0m
            ? new SettlementLineOutcome(Code, SettlementLineOutcome.Calculated, total, currencies[0], null, null, null, steps)
            : new SettlementLineOutcome(Code, SettlementLineOutcome.NotApplicable, 0m, currencies[0], "errors.hrm.bond.nothing_to_recover", null, null, steps);
    }

    /// <summary>The bonds to recover for a leaver: active, with the obligation running past the last working day (the same test as the database rule of the settlement).</summary>
    internal static Task<List<TrainingBond>> ActiveAsync(HrmDbContext db, Guid employmentId, DateOnly lastWorkingDay, CancellationToken ct) =>
        db.Set<TrainingBond>().AsNoTracking()
            .Where(b => b.EmploymentId == employmentId && b.Status == BondRules.Active && b.ObligationUntil > lastWorkingDay)
            .OrderBy(b => b.ObligationUntil).ThenBy(b => b.Id).ToListAsync(ct);
}
