using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// The contribution calculator (slice S1.37 Build items 1 to 5; FR-HRM-PAY-20, -21, -02; registered with the S1.35 engine as an <see cref="IStatutoryCalculator"/>).
/// It works out components whose version flags hold <c>contribution</c> (beside <c>statutory</c>): the employee's or the employer's share of the one scheme that sends a
/// share to the component.
/// <para>When a batch's snapshot is taken it freezes, per employee, on the period's last day (or the last day employed in it when the employee leaves earlier; ruling Q3):
/// every <c>contribution_scheme</c> policy of the company with its version in force (the policy code is the scheme code), the employee's S1.20d registration of each
/// scheme on that day (applicable, exempt with its reason, or none: ruling Q2, the registration decides), the work location of the assignment in force and its
/// <c>region_code</c> (kernel <see cref="IOrgStructure"/>), and the tables each applicable scheme names in the version in force that day (the company's own before the
/// tenant-wide one). The calculation itself is the pure <see cref="ContributionCalculation"/>. Without a scheme the employee is incomplete, never zero; an employee
/// without an applicable registration contributes nothing, with the reason in the trace. No rate, base or ceiling of any law is in this code (AS-4, R-239).</para>
/// </summary>
internal sealed class ContributionCalculator(HrmDbContext db, IOrgStructure org) : IStatutoryCalculator
{
    public string Code => ContributionCalculation.ContributionFlag;

    public bool AppliesTo(StatutoryComponent component) =>
        component is not null && component.Flags.TryGetValue(ContributionCalculation.ContributionFlag, out var on) && on;

    public async Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var answers = new Dictionary<Guid, JsonElement>();
        var ids = request.EmploymentIds.Distinct().ToList();
        if (ids.Count == 0 || !await AnyContributionComponentAsync(request, ct).ConfigureAwait(false))
        {
            return answers; // nobody in the company has a contribution component in force: nothing to read
        }

        var currency = await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == request.PayRunId).Select(r => r.CurrencyCode).FirstAsync(ct).ConfigureAwait(false);
        var days = await ReadDaysAsync(ids, request, ct).ConfigureAwait(false);
        var firstDay = days.Values.Min();
        var lastDay = days.Values.Max();

        // Every scheme of the company with the versions that may be in force on one of the employees' days.
        var schemes = await (from p in db.Set<Policy>().AsNoTracking()
                             join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                             where p.CompanyId == request.CompanyId && p.PolicyType == ContributionSchemePolicy.PolicyType && v.Status != "draft"
                                   && v.ValidFrom <= lastDay && (v.ValidTo == null || v.ValidTo > firstDay)
                             select new { p.Code, VersionId = v.Id, v.ValidFrom, v.ValidTo, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        var registrations = await db.Set<EmploymentStatutoryRegistration>().AsNoTracking()
            .Where(s => ids.Contains(s.EmploymentId) && s.ValidFrom <= lastDay && (s.ValidTo == null || s.ValidTo > firstDay))
            .Select(s => new { s.EmploymentId, s.Scheme, s.IsApplicable, s.ExemptionReason, s.ValidFrom, s.ValidTo }).ToListAsync(ct).ConfigureAwait(false);
        var assignments = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= lastDay && (a.ValidTo == null || a.ValidTo > firstDay))
            .Select(a => new { a.EmploymentId, a.LocationId, a.ValidFrom, a.ValidTo }).ToListAsync(ct).ConfigureAwait(false);
        var locations = assignments.Where(a => a.LocationId is not null).Select(a => a.LocationId!.Value).Distinct().ToList();
        var regions = await org.RegionsAsync(locations, ct).ConfigureAwait(false);

        var tableCache = new Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?>();
        foreach (var id in ids)
        {
            var on = days[id];
            var location = assignments.Where(a => a.EmploymentId == id && a.ValidFrom <= on && (a.ValidTo == null || a.ValidTo > on))
                .OrderByDescending(a => a.ValidFrom).Select(a => a.LocationId).FirstOrDefault();
            var region = location is { } l && regions.TryGetValue(l, out var r) && !string.IsNullOrWhiteSpace(r) ? r : null;
            var frozen = new List<ContributionFrozenScheme>();
            foreach (var version in schemes.Where(s => s.ValidFrom <= on && (s.ValidTo == null || s.ValidTo > on)).OrderBy(s => s.Code, StringComparer.Ordinal))
            {
                var row = registrations.Where(x => x.EmploymentId == id && string.Equals(x.Scheme, version.Code, StringComparison.OrdinalIgnoreCase) && x.ValidFrom <= on && (x.ValidTo == null || x.ValidTo > on))
                    .OrderByDescending(x => x.ValidFrom).FirstOrDefault();
                var registration = row is null ? ContributionFrozenScheme.NotRegistered : row.IsApplicable ? ContributionFrozenScheme.Applicable : ContributionFrozenScheme.Exempt;
                ContributionScheme scheme;
                try
                {
                    scheme = ContributionSchemePolicy.Read(version.Parameters.RootElement);
                }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    frozen.Add(new ContributionFrozenScheme(version.Code, version.VersionId, null, registration, row?.ExemptionReason, [], ContributionCalculation.SchemeInvalid, $"{version.Code} version {version.VersionId}"));
                    continue;
                }

                if (registration != ContributionFrozenScheme.Applicable)
                {
                    frozen.Add(new ContributionFrozenScheme(version.Code, version.VersionId, scheme, registration, row?.ExemptionReason, [], null, null));
                    continue; // no contribution: no table is read
                }

                var tables = new List<SnapshotTable>();
                string? problem = null;
                string? detail = null;
                foreach (var code in scheme.TableCodes())
                {
                    if (!tableCache.TryGetValue((code, on), out var table))
                    {
                        table = await StatutoryTableReader.InForceAsync(db, request.CompanyId, code, on, ct).ConfigureAwait(false);
                        tableCache[(code, on)] = table;
                    }

                    if (table is null)
                    {
                        continue; // the calculation names the missing table when it needs it
                    }

                    if (table.Currency is { } c && c != currency)
                    {
                        (problem, detail) = (ContributionCalculation.TableCurrency, $"{code}: {c}, pay group {currency}");
                        break;
                    }

                    tables.Add(table.Table);
                }

                frozen.Add(new ContributionFrozenScheme(version.Code, version.VersionId, scheme, registration, null, problem is null ? tables : [], problem, detail));
            }

            answers[id] = JsonSerializer.SerializeToElement(new ContributionFrozen(on, location, region, frozen), PaySnapshotCodec.Options);
        }

        return answers;
    }

    public StatutoryOutcome Calculate(StatutoryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var frozen = context.Frozen is { ValueKind: JsonValueKind.Object } element ? element.Deserialize<ContributionFrozen>(PaySnapshotCodec.Options) : null;
        var outcome = ContributionCalculation.Calculate(frozen, context.Component, context.Lines, context.Inputs, context.OffCycle);
        return new StatutoryOutcome(outcome.Amount, outcome.Problem, outcome.Steps, null, false, outcome.Base, outcome.Rate);
    }

    /// <summary>
    /// The day each employee's schemes, registration and location are read (ruling Q3): the period's last day, or the leaving date when it falls inside the period (the
    /// employment's separation date, or the last working day of an accepted separation: the separation job writes the employment's date only the day after).
    /// </summary>
    private async Task<Dictionary<Guid, DateOnly>> ReadDaysAsync(List<Guid> ids, StatutoryFreezeRequest r, CancellationToken ct)
    {
        var leaving = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.SeparationDate })
            .ToDictionaryAsync(e => e.Id, e => e.SeparationDate, ct).ConfigureAwait(false);
        var accepted = await db.Set<Separation>().AsNoTracking()
            .Where(x => ids.Contains(x.EmploymentId) && (x.Status == "accepted" || x.Status == "completed") && x.LastWorkingDay != null)
            .Select(x => new { x.EmploymentId, Day = x.LastWorkingDay!.Value }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var x in accepted)
        {
            var known = leaving.GetValueOrDefault(x.EmploymentId);
            leaving[x.EmploymentId] = known is { } d && d <= x.Day ? d : x.Day;
        }

        return ids.ToDictionary(id => id, id => leaving.GetValueOrDefault(id) is { } d && d < r.PeriodEnd ? (d < r.PeriodStart ? r.PeriodStart : d) : r.PeriodEnd);
    }

    private async Task<bool> AnyContributionComponentAsync(StatutoryFreezeRequest r, CancellationToken ct) =>
        (await db.Database.SqlQuery<bool>($"""
            select exists (
                select 1 from hrm.pay_component_versions v join hrm.pay_components c on c.id = v.component_id
                where c.company_id = {r.CompanyId} and (v.statutory_flags ->> 'contribution') = 'true'
                  and v.valid_from <= {r.PeriodEnd} and (v.valid_to is null or v.valid_to > {r.PeriodStart})) as "Value"
            """).ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();
}
