using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Gratuity;

/// <summary>
/// The gratuity calculator (slice S1.37 Build item 7, ruling Q5; FR-HRM-PAY-26, FR-HRM-CMP-04, -07): <see cref="IGratuityCalculator"/> for the "as of" figure and the S1.44b
/// liability accrual, and the <c>gratuity</c> <see cref="ISettlementCalculator"/> for the S1.43 final settlement: one answer for all three.
/// <para>It freezes, for the person and date: the last day of service counted (the date, or the leaving date when earlier: the employment's separation date or the last
/// working day of an accepted or completed separation) and the separation kind; the <c>gratuity</c> policy in force on that day by the S1.23 assignments (or the version
/// a preview names) and whether its entitlement rule is met by the person's attributes on that day; the wage parts (the compensation in force on that day, or the lines
/// of the last N final regular payroll results whose period ended by that day, each with its component's flags in force on the period's end); and the tables the
/// policy names in the version in force on that day (the company's own before the tenant-wide one, <see cref="StatutoryTableReader"/>). The calculation is the pure
/// <see cref="GratuityCalculation"/>. Without a policy the answer is "rule missing", never zero. No number of any law is in this code (AS-4, R-239).</para>
/// <para>No permission, data scope or field security is applied (in-process contract); it reads through the HR context it is given, so a job chunk sees its own rows.</para>
/// </summary>
internal sealed class GratuityCalculator(HrmDbContext db, IPolicyResolver policies, IOrgStructure org) : IGratuityCalculator, ISettlementCalculator
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public string Code => GratuityCalculation.Code;

    public Task<GratuityAmount?> AmountAsync(GratuityRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CalculateAsync(request, null, cancellationToken);
    }

    public async Task<SettlementLineOutcome?> CalculateAsync(SettlementCalculationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var amount = await CalculateAsync(new GratuityRequest(request.EmploymentId, request.LastWorkingDay), request.SeparationKind, cancellationToken).ConfigureAwait(false);
        if (amount is null)
        {
            return null;
        }

        var status = amount.Status switch
        {
            GratuityAmount.Calculated => SettlementLineOutcome.Calculated,
            GratuityAmount.NotEntitled => SettlementLineOutcome.NotApplicable,
            GratuityAmount.RuleMissing => SettlementLineOutcome.RuleMissing,
            _ => SettlementLineOutcome.Incomplete,
        };
        return new SettlementLineOutcome(Code, status, amount.Amount, amount.CurrencyCode, amount.ReasonKey, amount.PolicyCode, amount.PolicyVersionId, amount.Steps);
    }

    /// <summary>The frozen data of one person and date (also what the tests and the preview read).</summary>
    internal async Task<(GratuityFrozen Frozen, Guid CompanyId)?> FreezeAsync(GratuityRequest request, string? separationKind, CancellationToken ct)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EmploymentId, ct).ConfigureAwait(false);
        if (employment is null)
        {
            return null;
        }

        // The last day of service counted and the separation kind.
        var separation = await db.Set<Separation>().AsNoTracking()
            .Where(x => x.EmploymentId == employment.Id && (x.Status == "accepted" || x.Status == "completed") && x.LastWorkingDay != null)
            .OrderByDescending(x => x.LastWorkingDay).Select(x => new { x.Kind, x.ExitReasonCode, Day = x.LastWorkingDay!.Value }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        DateOnly? leaving = employment.SeparationDate is { } sd && (separation is null || sd <= separation.Day) ? sd : separation?.Day;
        var left = leaving is { } l && l <= request.AsOf;
        var end = left ? leaving!.Value : request.AsOf;
        var kind = separationKind ?? (left ? separation?.Kind : null); // a settlement names the kind of the leaving it settles

        GratuityFrozen Failed(string? problem, string? detail, string? code = null, Guid? version = null) =>
            new(request.AsOf, employment.ServiceStartDate, end, kind, code, version, null, null, null, [], 0, [], problem, detail);

        // The policy: the version a preview names, or the one in force by the assignments.
        string code;
        Guid versionId;
        JsonElement parameters;
        PolicyAttributes? attributes;
        if (request.PolicyVersionId is { } wanted)
        {
            var named = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                               join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                               where v.Id == wanted && p.CompanyId == employment.CompanyId && p.PolicyType == GratuityPolicy.PolicyType
                               select new { p.Code, v.Id, v.Parameters }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (named is null)
            {
                return (Failed(GratuityCalculation.VersionUnknown, wanted.ToString(), "?", wanted), employment.CompanyId);
            }

            (code, versionId, parameters) = (named.Code, named.Id, named.Parameters.RootElement.Clone());
            attributes = await PolicyAttributeReader.OneAsync(db, employment.Id, end, ct).ConfigureAwait(false);
        }
        else
        {
            var resolution = await policies.ResolveAsync(employment.Id, GratuityPolicy.PolicyType, end, ct).ConfigureAwait(false);
            if (resolution?.Policy is not { } match)
            {
                return (Failed(GratuityCalculation.NoRule, $"no gratuity policy applies on {end:yyyy-MM-dd} ({resolution?.Reason ?? "no employment"})"), employment.CompanyId);
            }

            (code, versionId, parameters) = (match.PolicyCode, match.VersionId, match.Parameters);
            attributes = resolution.Attributes;
        }

        GratuityRule rule;
        try
        {
            rule = GratuityPolicy.Read(parameters);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (Failed(GratuityCalculation.RuleInvalid, $"{code} version {versionId}", code, versionId), employment.CompanyId);
        }

        var exitReason = GratuityExitReason.Of(rule.Entitlement.ExcludedExitReasons, kind, separation?.ExitReasonCode); // G7 (R-3765)

        // The entitlement rule on the person's attributes of the last day.
        bool? ruleMet = null;
        if (GratuityPolicy.EntitlementRule(parameters) is { } entitlement && attributes is not null)
        {
            var roots = PolicyRules.SubtreeRoots(entitlement).Distinct().ToList();
            var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, end, ct).ConfigureAwait(false);
            ruleMet = PolicyRules.Evaluate(entitlement, attributes, subtrees).Met;
        }

        if (rule.Entitlement.Method == GratuityPolicy.None)
        {
            return (new GratuityFrozen(request.AsOf, employment.ServiceStartDate, end, kind, code, versionId, rule, ruleMet, null, [], 0, [], null, null), employment.CompanyId);
        }

        // The wage parts.
        var (currencies, parts, periods) = rule.Wage!.Source == GratuityPolicy.Compensation
            ? await CompensationAsync(employment, end, ct).ConfigureAwait(false)
            : await ResultsAsync(employment, end, rule.Wage.Periods ?? 1, ct).ConfigureAwait(false);

        if (currencies.Count > 1)
        {
            return (Failed(GratuityCalculation.WageCurrencies, string.Join(", ", currencies), code, versionId) with { Rule = rule }, employment.CompanyId);
        }

        var currency = currencies.Count == 1 ? currencies[0] : null;
        if (rule.Wage.Source == GratuityPolicy.Compensation && await Engine.PeriodRates.OtherCurrencyAsync(db, employment.Id, end, currency, ct).ConfigureAwait(false) is { } paidIn)
        {
            return (Failed(GratuityCalculation.WageOtherCurrency, $"salary {currency}, pay group {paidIn}", code, versionId) with { Rule = rule }, employment.CompanyId);
        }

        // The tables the policy names, in the version in force on the last day.
        var tables = new List<SnapshotTable>();
        foreach (var table in rule.TableCodes())
        {
            var frozen = await StatutoryTableReader.InForceAsync(db, employment.CompanyId, table, end, ct).ConfigureAwait(false);
            if (frozen is null)
            {
                continue; // the calculation names the missing table when it needs it
            }

            if (frozen.Currency is { } c && currency is not null && c != currency)
            {
                return (Failed(GratuityCalculation.TableCurrency, $"{table}: {c}, wage {currency}", code, versionId) with { Rule = rule }, employment.CompanyId);
            }

            tables.Add(frozen.Table);
        }

        var cover = rule.Service?.ExcludeFundPeriods is { } fund ? await FundCoverAsync(employment, fund, end, ct).ConfigureAwait(false) : null;
        return (new GratuityFrozen(request.AsOf, employment.ServiceStartDate, end, kind, code, versionId, rule, ruleMet, currency, parts, periods, tables, null, null) { FundCover = cover, ExitReason = exitReason },
            employment.CompanyId);
    }

    /// <summary>
    /// S1.54c G7 (CR-126 S1.54c detail f): the spans of the person's applicable statutory registrations of the schemes the policy names, or whose company
    /// <c>contribution_scheme</c> policy has one of the purposes it names (the purpose of that policy's version in force on the last day of service, else its latest
    /// version before it); the registration is the per-period attribute that says an employer fund covered the person.
    /// </summary>
    private async Task<IReadOnlyList<GratuityCover>> FundCoverAsync(Employment employment, GratuityFundExclusion fund, DateOnly end, CancellationToken ct)
    {
        // The employments of the same service (review S1.54c finding 3): a transfer that kept the service start brings the fund years of the earlier company.
        var chain = await ServiceChainAsync(employment, ct).ConfigureAwait(false);
        var ids = chain.Select(e => e.Id).ToList();
        var companyOf = chain.ToDictionary(e => e.Id, e => e.CompanyId);
        var registrations = await db.Set<EmploymentStatutoryRegistration>().AsNoTracking()
            .Where(r => ids.Contains(r.EmploymentId) && r.IsApplicable && r.ValidFrom <= end)
            .Select(r => new { r.EmploymentId, r.Scheme, r.ValidFrom, r.ValidTo }).ToListAsync(ct).ConfigureAwait(false);
        var named = new HashSet<string>(fund.Schemes, StringComparer.Ordinal);
        var byPurpose = new HashSet<(Guid Company, string Code)>();
        if (fund.Purposes.Count > 0)
        {
            // A scheme's purpose is that of the contribution_scheme policy of its code in the company of the registration's employment.
            var codes = registrations.Select(r => r.Scheme).Distinct().ToList();
            var companies = chain.Select(e => e.CompanyId).Distinct().ToList();
            var versions = await (from p in db.Set<Policy>().AsNoTracking()
                                  join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                                  where companies.Contains(p.CompanyId) && p.PolicyType == ContributionSchemePolicy.PolicyType && codes.Contains(p.Code) && v.Status != "draft" && v.ValidFrom <= end
                                  select new { p.CompanyId, p.Code, v.ValidFrom, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
            foreach (var latest in versions.GroupBy(v => (v.CompanyId, v.Code)).Select(g => g.OrderByDescending(v => v.ValidFrom).First()))
            {
                var root = latest.Parameters.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("purpose", out var purpose) && purpose.ValueKind == JsonValueKind.String
                    && fund.Purposes.Contains(purpose.GetString()!, StringComparer.Ordinal))
                {
                    byPurpose.Add((latest.CompanyId, latest.Code));
                }
            }
        }

        return [.. registrations.Where(r => named.Contains(r.Scheme) || byPurpose.Contains((companyOf[r.EmploymentId], r.Scheme)))
            .OrderBy(r => r.ValidFrom).Select(r => new GratuityCover(r.Scheme, r.ValidFrom, r.ValidTo))];
    }

    /// <summary>
    /// The employment and the earlier employments of the same service: back through <c>previous_employment_id</c> while the service start stays the same (a transfer
    /// or rehire that kept the service, S1.20c); at most 50 steps.
    /// </summary>
    private async Task<IReadOnlyList<(Guid Id, Guid CompanyId)>> ServiceChainAsync(Employment employment, CancellationToken ct)
    {
        var chain = new List<(Guid Id, Guid CompanyId)> { (employment.Id, employment.CompanyId) };
        var previous = employment.PreviousEmploymentId;
        while (previous is { } id && chain.Count < 50 && chain.All(c => c.Id != id))
        {
            var earlier = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == id)
                .Select(e => new { e.Id, e.CompanyId, e.ServiceStartDate, e.PreviousEmploymentId }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (earlier is null || earlier.ServiceStartDate != employment.ServiceStartDate)
            {
                break;
            }

            chain.Add((earlier.Id, earlier.CompanyId));
            previous = earlier.PreviousEmploymentId;
        }

        return chain;
    }

    private async Task<GratuityAmount?> CalculateAsync(GratuityRequest request, string? separationKind, CancellationToken ct)
    {
        if (await FreezeAsync(request, separationKind, ct).ConfigureAwait(false) is not { } pair)
        {
            return null;
        }

        var f = pair.Frozen;
        var outcome = GratuityCalculation.Calculate(f);
        return new GratuityAmount(
            request.EmploymentId, request.AsOf, f.ServiceEnd, outcome.Status, outcome.Amount, f.Currency, outcome.ReasonKey, f.PolicyCode == "?" ? null : f.PolicyCode,
            f.PolicyVersionId, f.ServiceStart, outcome.Service?.Years, outcome.Service?.Months, outcome.Service?.Days, outcome.CountedYears, outcome.Wage, f.SeparationKind, outcome.Steps);
    }

    /// <summary>The compensation in force on the day: every line with its component's kind and flags (the version in force on the day) and its fixed amount.</summary>
    private async Task<(IReadOnlyList<string> Currencies, List<GratuityWagePart> Parts, int Periods)> CompensationAsync(Employment employment, DateOnly day, CancellationToken ct)
    {
        var assignment = await db.Set<CompensationAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (assignment is null)
        {
            return ([], [], 0);
        }

        var lines = await (from l in db.Set<CompensationLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where l.AssignmentId == assignment.Id
                           select new { c.Id, c.Code, c.Kind, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        var flags = await FlagsAsync([.. lines.Select(l => l.Id)], day, ct).ConfigureAwait(false);
        var source = $"compensation from {assignment.ValidFrom:yyyy-MM-dd}";
        return ([assignment.CurrencyCode],
            [.. lines.OrderBy(l => l.Code, StringComparer.Ordinal).Select(l => new GratuityWagePart(source, day, l.Code, l.Kind, flags.GetValueOrDefault(l.Id, []), l.Amount))], 0);
    }

    /// <summary>
    /// The lines of the person's final results (runs locked or later, kind <c>regular</c>, or <c>correction</c> where a reversed result was paid again) of the last
    /// <paramref name="count"/> pay periods that ended by the day, each with its component's kind and flags on the period's end; the number of periods found. A reversed
    /// result paid nothing and is left out, as every other reader of what was paid does (review S1.54c finding 1). The employments of the same service (a transfer that
    /// kept the service start) count with this one (review S1.54c finding 3).
    /// </summary>
    private async Task<(IReadOnlyList<string> Currencies, List<GratuityWagePart> Parts, int Periods)> ResultsAsync(Employment employment, DateOnly day, int count, CancellationToken ct)
    {
        var service = (await ServiceChainAsync(employment, ct).ConfigureAwait(false)).Select(e => e.Id).ToList();
        var periods = await (from r in db.Set<PayResult>().AsNoTracking()
                             join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                             join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                             where service.Contains(r.EmploymentId) && Final.Contains(run.Status) && (run.Kind == PayRunKinds.Regular || run.Kind == PayRunKinds.Correction)
                                   && p.EndDate <= day && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                             select new { r.Id, p.EndDate, p.PeriodNo, p.TaxYear, run.CurrencyCode }).ToListAsync(ct).ConfigureAwait(false);
        var chosen = periods.GroupBy(p => p.EndDate).OrderByDescending(g => g.Key).Take(count).ToList();
        if (chosen.Count == 0)
        {
            return ([], [], 0);
        }

        var resultIds = chosen.SelectMany(g => g.Select(r => r.Id)).ToList();
        var ends = chosen.SelectMany(g => g.Select(r => (r.Id, End: g.Key, Label: $"{g.First().TaxYear}/{g.First().PeriodNo}"))).ToDictionary(x => x.Id);
        var lines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where resultIds.Contains(l.ResultId)
                           select new { l.ResultId, c.Id, c.Code, c.Kind, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        var parts = new List<GratuityWagePart>();
        foreach (var group in lines.GroupBy(l => ends[l.ResultId].End).OrderBy(g => g.Key))
        {
            var flags = await FlagsAsync([.. group.Select(l => l.Id).Distinct()], group.Key, ct).ConfigureAwait(false);
            parts.AddRange(group.OrderBy(l => l.Code, StringComparer.Ordinal)
                .Select(l => new GratuityWagePart("period " + ends[l.ResultId].Label, group.Key, l.Code, l.Kind, flags.GetValueOrDefault(l.Id, []), l.Amount)));
        }

        return ([.. chosen.SelectMany(g => g).Select(r => r.CurrencyCode).Distinct().Order(StringComparer.Ordinal)], parts, chosen.Count);
    }

    /// <summary>The flags set true on the version of each component in force on the day.</summary>
    private async Task<Dictionary<Guid, IReadOnlyList<string>>> FlagsAsync(List<Guid> components, DateOnly day, CancellationToken ct)
    {
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => components.Contains(v.ComponentId) && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        return versions.GroupBy(v => v.ComponentId).ToDictionary(g => g.Key, g =>
        {
            var root = g.OrderByDescending(v => v.ValidFrom).First().StatutoryFlags.RootElement;
            IReadOnlyList<string> set = root.ValueKind == JsonValueKind.Object
                ? [.. root.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.True).Select(p => p.Name).Order(StringComparer.Ordinal)]
                : [];
            return set;
        });
    }
}
