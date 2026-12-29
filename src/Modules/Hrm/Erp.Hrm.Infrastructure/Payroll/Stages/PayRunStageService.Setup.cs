using System.Data.Common;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// What the validation says about a pay set-up that cannot be right (slice G6, CR-233, R-3280 to R-3284): the pure <see cref="PaySetupChecks"/> asked for each employee's frozen data, and the people who are in no run
/// because they are in no pay group (<see cref="OutsidePayGroups"/>). Nothing here changes an amount.
/// </summary>
internal sealed partial class PayRunStageService
{
    /// <summary>How many people outside every pay group the flags list names (the count covers all).</summary>
    private const int OutsideShown = 200;

    /// <summary>The kinds of run whose payments the tax rule of the person looks at: an advance, a claim, a released salary and an early payment are no income of their own.</summary>
    private static readonly string[] Taxed = [PayRunKinds.Regular, PayRunKinds.FinalSettlement, PayRunKinds.Correction, PayRunKinds.Bonus];

    private async Task SetupFlagsAsync(PayRun run, Dictionary<Guid, List<string>> flags, Dictionary<Guid, PaySnapshot> snapshots, Dictionary<Guid, List<SetupLine>> lines, string frequency, CancellationToken ct)
    {
        if (snapshots.Count == 0)
        {
            return;
        }

        var frozen = Taxed.Contains(run.Kind) ? snapshots.ToDictionary(s => s.Key, s => PaySetupChecks.TaxOf(s.Value)) : [];

        // The tax calculator freezes nothing for whoever is calculated while the company has no income tax part: for each of them the policy itself says whether a tax rule applies, whatever the others hold (R-3490).
        var ruled = await RuledAsync(run, [.. frozen.Where(f => f.Value is null).Select(f => snapshots[f.Key]).Where(s => !PaySetupChecks.HasIncomeTax(s))], ct).ConfigureAwait(false);
        var structures = snapshots.Values.Select(PaySetupChecks.StructureOf).OfType<Guid>().Distinct().ToList();
        var rules = await db.Set<SalaryStructure>().AsNoTracking().Where(s => structures.Contains(s.Id)).Select(s => new { s.Id, s.AssignRule }).ToDictionaryAsync(s => s.Id, s => s.AssignRule, ct).ConfigureAwait(false);
        foreach (var (id, snapshot) in snapshots)
        {
            var own = flags[id];
            own.AddRange(PaySetupChecks.UnreadQuantities(snapshot, lines.GetValueOrDefault(id) ?? []));
            if (PaySetupChecks.TakesLeaveTwice(snapshot, lines.GetValueOrDefault(id) ?? []))
            {
                own.Add(PayFlags.LeaveTakenTwice);
            }

            if (PaySetupChecks.HasDaysWithoutSalary(snapshot))
            {
                own.Add(PayFlags.DaysWithoutSalary);
            }

            if (PaySetupChecks.HasDaysWithoutPayGroup(snapshot))
            {
                own.Add(PayFlags.DaysWithoutPayGroup);
            }

            if (PaySetupChecks.StructureOf(snapshot) is { } structure && rules.GetValueOrDefault(structure) is { } meant && !PaySetupChecks.MeantFor(snapshot, meant.RootElement))
            {
                own.Add(PayFlags.StructureNotForPerson);
            }

            if (frequency != PayPeriodRules.Monthly && PaySetupChecks.UsesMonthlyAmount(snapshot, lines.GetValueOrDefault(id) ?? []))
            {
                own.Add(PayFlags.MonthlyAmountUndivided);
            }

            if (!frozen.TryGetValue(id, out var tax))
            {
                continue;
            }

            if ((ruled.Contains(id) || tax is { Problem: not TaxCalculation.NoRule }) && !PaySetupChecks.HasIncomeTax(snapshot))
            {
                own.Add(PayFlags.TaxComponentMissing);
            }

            if (tax?.Rule is { } rule && PaySetupChecks.WithoutTaxWord(snapshot, rule, lines.GetValueOrDefault(id) ?? []) is { Count: > 0 } parts)
            {
                own.Add(PayFlags.TaxWordMissing);
                own.AddRange(parts.Select(PayFlags.TaxWordPart));
            }
        }
    }

    /// <summary>The employees a tax rule in force applies to on their last day in the run, decided from one reading of the company's people and assignments per day.</summary>
    private async Task<HashSet<Guid>> RuledAsync(PayRun run, List<PaySnapshot> snapshots, CancellationToken ct)
    {
        var type = policyTypes.Find(TaxRulePolicy.PolicyType)!;
        var resolver = new PolicyResolver(db, policyTypes, org);
        var found = new HashSet<Guid>();
        foreach (var day in snapshots.GroupBy(s => s.Employment.Employed.Count == 0 ? s.Run.PeriodEnd : s.Employment.Employed.Max(r => r.To)))
        {
            var set = await resolver.SetAsync(type, run.CompanyId, day.Key, ct).ConfigureAwait(false);
            if (set.Assignments.Count == 0)
            {
                continue;
            }

            var people = await PolicyAttributeReader.OfAsync(db, [.. day.Select(s => s.Employment.EmploymentId)], day.Key, ct).ConfigureAwait(false);
            found.UnionWith(people.Where(p => PolicyResolver.Decide(type, p, day.Key, set).Policy is not null).Select(p => p.EmploymentId));
        }

        return found;
    }

    /// <summary>
    /// B27 (R-3284): what the flags list says about people in no pay group: how many there are in the company, and the numbers of those the caller may see. Null for a run that asks nobody: an off-cycle run, or a
    /// final one (its month is over; the headcount report still lists them).
    /// </summary>
    private async Task<object?> OutsideAsync(PayRun run, CancellationToken ct)
    {
        if (run.Kind != PayRunKinds.Regular || PayVarianceReader.Final.Contains(run.Status) || run.Status == "cancelled")
        {
            return null;
        }

        var people = await OutsidePayGroups.ToNameAsync(db, run, ct).ConfigureAwait(false);
        var ids = people.Select(p => p.EmploymentId).ToList();
        var seen = ids.Count == 0 ? [] : (await (await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)), EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        return new
        {
            flag = PayFlags.NotInPayGroup,
            total = people.Count,
            items = people.Where(p => seen.Contains(p.EmploymentId)).Take(OutsideShown).Select(p => new { employmentId = p.EmploymentId, employeeNo = p.EmployeeNo, hasSalary = p.HasSalary }).ToList(),
        };
    }

    /// <summary>
    /// Accepts that the listed people are in no pay group, with the reason (R-3284): the run's stage log keeps whom and why, so no later run names them again once this one is locked, and each acceptance is an override
    /// for the exception report as the acceptance of a flag is.
    /// </summary>
    private async Task<PeopleResult?> AcceptOutsideAsync(PayRun run, List<Guid> listed, string reason, DbTransaction tx, CancellationToken ct)
    {
        var named = run.Kind == PayRunKinds.Regular ? (await OutsidePayGroups.ToNameAsync(db, run, ct).ConfigureAwait(false)).Select(p => p.EmploymentId).ToHashSet() : [];
        if (listed.Where(id => !named.Contains(id)).Select(id => (Guid?)id).FirstOrDefault() is { } unknown)
        {
            return PeopleResult.Conflict(FlagNotRaised, new Dictionary<string, object?> { ["employmentId"] = unknown, ["flag"] = PayFlags.NotInPayGroup });
        }

        var seen = await (await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => listed.Contains(e.Id)), EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false)).CountAsync(ct).ConfigureAwait(false);
        if (seen != listed.Count)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [PayRunService.NotInRun] });
        }

        foreach (var id in listed)
        {
            await audit.RecordAsync("hrm.pay_run.flag_accepted", PayRunEvents.AggregateType, run.Id,
                new { kind = "override", permission = PayRunPermissions.FlagsAccept, pay_run_id = run.Id, run_no = run.RunNo, employment_id = id, flag = PayFlags.NotInPayGroup, reason }, tx, ct).ConfigureAwait(false);
        }

        return null;
    }
}
