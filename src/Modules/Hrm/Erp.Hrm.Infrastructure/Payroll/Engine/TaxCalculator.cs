using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// The income tax calculator (slice S1.36 Build items 3 to 5; FR-HRM-PAY-17, -21, -22; registered with the S1.35 engine as an
/// <see cref="IStatutoryCalculator"/>). It works out components whose version flags hold <c>income_tax</c> (beside <c>statutory</c>).
/// <para>When a batch's snapshot is taken it freezes, per employee: the <c>tax_rule</c> policy in force on the period's last day (or the separation date
/// when earlier) through <see cref="IPolicyResolver"/>; the tables the rule names in the version its table date picks (the company's own before the
/// tenant-wide one); the pay group's periods of the tax year (left from this one, up to the separation date); the true-up reason (the year's last period
/// or the leaver's); the year to date of this employer computed from the lines of earlier results of the tax year in runs not cancelled (ruling Q2: never
/// a stored running total; a run of the same period counts once locked); the previous employers' income and tax of the tax year; the verified amounts of
/// declared credits. The calculation itself is the pure <see cref="TaxCalculation"/>. Without a rule the employee is incomplete ("no tax rule"), never
/// zero. No tax value is in this code (AS-4, R-235).</para>
/// </summary>
internal sealed class TaxCalculator(HrmDbContext db, IPolicyResolver policies) : IStatutoryCalculator
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public string Code => TaxCalculation.IncomeTaxFlag;

    public bool AppliesTo(StatutoryComponent component) =>
        component is not null && component.Flags.TryGetValue(TaxCalculation.IncomeTaxFlag, out var on) && on;

    public async Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var answers = new Dictionary<Guid, JsonElement>();
        var ids = request.EmploymentIds.ToList();
        if (ids.Count == 0 || !await AnyTaxComponentAsync(request, ct).ConfigureAwait(false))
        {
            return answers; // nobody in the company has an income tax component in force: nothing to read
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == request.PayPeriodId, ct).ConfigureAwait(false);
        var group = await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == period.PayGroupId, ct).ConfigureAwait(false);
        var currency = await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == request.PayRunId).Select(r => r.CurrencyCode).FirstAsync(ct).ConfigureAwait(false);
        var periods = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.PayGroupId == period.PayGroupId && p.TaxYear == request.TaxYear)
            .Select(p => new { p.PeriodNo, p.StartDate, p.EndDate }).ToListAsync(ct).ConfigureAwait(false);
        var separations = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.SeparationDate })
            .ToDictionaryAsync(e => e.Id, e => e.SeparationDate, ct).ConfigureAwait(false);

        var yearToDate = await YearToDateAsync(request, ids, ct).ConfigureAwait(false);
        var previous = await db.Set<PreviousEmployerIncome>().AsNoTracking().Where(p => ids.Contains(p.EmploymentId) && p.TaxYear == request.TaxYear)
            .GroupBy(p => p.EmploymentId).Select(g => new { Id = g.Key, Income = g.Sum(p => p.TaxableIncome), Tax = g.Sum(p => p.TaxDeducted) })
            .ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var credits = await (from d in db.Set<TaxDeclaration>().AsNoTracking()
                             join l in db.Set<TaxDeclarationLine>().AsNoTracking() on d.Id equals l.DeclarationId
                             where ids.Contains(d.EmploymentId) && d.TaxYear == request.TaxYear && d.Status != "draft" && l.VerifiedAmount != null
                             select new { d.EmploymentId, l.Kind, Amount = l.VerifiedAmount!.Value }).ToListAsync(ct).ConfigureAwait(false);

        var tableCache = new Dictionary<(string Code, DateOnly On), FrozenTable?>();
        foreach (var id in ids)
        {
            var separation = separations.GetValueOrDefault(id);
            var asOf = separation is { } sep && sep < request.PeriodEnd ? (sep < request.PeriodStart ? request.PeriodStart : sep) : request.PeriodEnd;
            var frozen = await FreezeOneAsync(id, asOf).ConfigureAwait(false);
            answers[id] = JsonSerializer.SerializeToElement(frozen, PaySnapshotCodec.Options);

            async Task<TaxFrozen> FreezeOneAsync(Guid employmentId, DateOnly on)
            {
                var resolution = await policies.ResolveAsync(employmentId, TaxRulePolicy.PolicyType, on, ct).ConfigureAwait(false);
                if (resolution?.Policy is not { } match)
                {
                    return TaxFrozen.Failed(TaxCalculation.NoRule, $"no tax rule for tax year {request.TaxYear} ({resolution?.Reason ?? "no employment"})", request.TaxYear);
                }

                TaxRule rule;
                try
                {
                    rule = TaxRulePolicy.Read(match.Parameters);
                }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    return TaxFrozen.Failed(TaxCalculation.RuleInvalid, $"{match.PolicyCode} version {match.VersionId}", request.TaxYear);
                }

                if (rule.TaxYearStartMonth != group.TaxYearStartMonth)
                {
                    return TaxFrozen.Failed(TaxCalculation.YearMismatch, $"{match.PolicyCode}: rule starts in month {rule.TaxYearStartMonth}, pay group in month {group.TaxYearStartMonth}", request.TaxYear);
                }

                // Periods of the tax year: in the year, left from this one (none after the separation date), and the true-up reason.
                var lastDay = separation;
                var left = periods.Count(p => p.PeriodNo >= request.PeriodNo && (lastDay is null || p.StartDate <= lastDay));
                if (periods.Count == 0 || left == 0)
                {
                    return TaxFrozen.Failed(TaxCalculation.PeriodMissing, $"pay group {group.Code}, tax year {request.TaxYear}", request.TaxYear);
                }

                string? trueUp = separation is { } s && s <= request.PeriodEnd ? TaxFrozen.Leaver
                    : !periods.Any(p => p.PeriodNo > request.PeriodNo) ? TaxFrozen.YearEnd : null;

                // Tables in the version the rule's date picks.
                var tableDay = rule.TableDate == TaxRulePolicy.TaxYearStart ? PayPeriodRules.TaxYearStart(request.TaxYear, rule.TaxYearStartMonth) : request.PeriodEnd;
                var tables = new List<SnapshotTable>();
                foreach (var code in rule.TableCodes())
                {
                    if (!tableCache.TryGetValue((code, tableDay), out var table))
                    {
                        table = await TableAsync(request.CompanyId, code, tableDay, ct).ConfigureAwait(false);
                        tableCache[(code, tableDay)] = table;
                    }

                    if (table is null)
                    {
                        continue; // the calculation names the missing table when it needs it
                    }

                    if (table.Currency is { } c && c != currency)
                    {
                        return TaxFrozen.Failed(TaxCalculation.TableCurrency, $"{code}: {c}, pay group {currency}", request.TaxYear);
                    }

                    tables.Add(table.Table);
                }

                var (ytd, paid) = yearToDate.GetValueOrDefault(employmentId, ([], 0));
                var prev = previous.GetValueOrDefault(employmentId);
                return new TaxFrozen(
                    null, null, match.VersionId, match.PolicyCode, rule, request.TaxYear, periods.Count, left, paid, trueUp, ytd,
                    prev?.Income ?? 0m, prev?.Tax ?? 0m,
                    [.. credits.Where(c => c.EmploymentId == employmentId).GroupBy(c => c.Kind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new TaxCreditAmount(g.Key, g.Sum(c => c.Amount)))],
                    tables);
            }
        }

        return answers;
    }

    public StatutoryOutcome Calculate(StatutoryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var frozen = context.Frozen is { ValueKind: JsonValueKind.Object } element ? element.Deserialize<TaxFrozen>(PaySnapshotCodec.Options) : null;
        var outcome = TaxCalculation.Calculate(frozen, context.Lines);
        return new StatutoryOutcome(outcome.Amount, outcome.Problem, outcome.Steps, outcome.Facts, outcome.Refund);
    }

    private async Task<bool> AnyTaxComponentAsync(StatutoryFreezeRequest r, CancellationToken ct) =>
        (await db.Database.SqlQuery<bool>($"""
            select exists (
                select 1 from hrm.pay_component_versions v join hrm.pay_components c on c.id = v.component_id
                where c.company_id = {r.CompanyId} and (v.statutory_flags ->> 'income_tax') = 'true'
                  and v.valid_from <= {r.PeriodEnd} and (v.valid_to is null or v.valid_to > {r.PeriodStart})) as "Value"
            """).ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>
    /// The lines of this employer's earlier results of the tax year, by employment, component kind and the flags the component version had on the period's last
    /// day (ruling Q2): results of runs not cancelled and not this one, of earlier periods, or of this period once locked (an off-cycle run of the same period);
    /// and the number of earlier periods with a result.
    /// </summary>
    private async Task<Dictionary<Guid, (IReadOnlyList<TaxYearToDateLine> Lines, int Paid)>> YearToDateAsync(StatutoryFreezeRequest r, List<Guid> ids, CancellationToken ct)
    {
        var rows = await (from res in db.Set<PayResult>().AsNoTracking()
                          join run in db.Set<PayRun>().AsNoTracking() on res.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on res.PayPeriodId equals p.Id
                          join l in db.Set<PayResultLine>().AsNoTracking() on res.Id equals l.ResultId
                          join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                          where ids.Contains(res.EmploymentId) && res.TaxYear == r.TaxYear && run.Id != r.PayRunId && run.Status != "cancelled"
                                && (p.StartDate < r.PeriodStart || (p.Id == r.PayPeriodId && Final.Contains(run.Status)))
                          select new { res.EmploymentId, res.PayPeriodId, p.StartDate, p.EndDate, l.ComponentId, c.Kind, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var componentIds = rows.Select(x => x.ComponentId).Distinct().ToList();
        var versions = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.ValidTo, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        IReadOnlyList<string> FlagsOn(Guid component, DateOnly day)
        {
            var v = versions.Where(x => x.ComponentId == component && x.ValidFrom <= day && (x.ValidTo == null || x.ValidTo > day)).OrderByDescending(x => x.ValidFrom).FirstOrDefault();
            return v is null ? [] : [.. v.StatutoryFlags.RootElement.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.True).Select(f => f.Name).Order(StringComparer.Ordinal)];
        }

        return rows.GroupBy(x => x.EmploymentId).ToDictionary(
            g => g.Key,
            g => ((IReadOnlyList<TaxYearToDateLine>)[.. g.Select(x => (x.Kind, Flags: FlagsOn(x.ComponentId, x.EndDate), x.Amount))
                    .GroupBy(x => (x.Kind, Key: string.Join(',', x.Flags)))
                    .OrderBy(x => x.Key.Kind, StringComparer.Ordinal).ThenBy(x => x.Key.Key, StringComparer.Ordinal)
                    .Select(x => new TaxYearToDateLine(x.Key.Kind, x.First().Flags, x.Sum(y => y.Amount)))],
                  g.Where(x => x.StartDate < r.PeriodStart).Select(x => x.PayPeriodId).Distinct().Count()));
    }

    private sealed record FrozenTable(SnapshotTable Table, string? Currency);

    /// <summary>The version of a table in force on the day, the company's own before the tenant-wide one, with its rows (null when none).</summary>
    private async Task<FrozenTable?> TableAsync(Guid company, string code, DateOnly on, CancellationToken ct)
    {
        var head = (await db.Set<StatutoryTable>().AsNoTracking()
                .Where(t => t.Code == code && (t.CompanyId == company || t.CompanyId == null) && t.ValidFrom <= on && (t.ValidTo == null || t.ValidTo > on))
                .ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(t => t.CompanyId == null ? 1 : 0).FirstOrDefault();
        if (head is null)
        {
            return null;
        }

        var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(x => x.TableId == head.Id).OrderBy(x => x.Seq).ToListAsync(ct).ConfigureAwait(false);
        var currencies = rows.Select(x => x.CurrencyCode).Where(c => c is not null).Distinct().ToList();
        return new FrozenTable(
            new SnapshotTable(head.Code, head.Id, head.ValidFrom, head.Kind, [.. rows.Select(x => new SnapshotTableRow(x.Seq, x.LowerBound, x.UpperBound, x.FixedAmount, x.Rate, x.Key))]),
            currencies.Count == 0 ? null : currencies.Count == 1 ? currencies[0] : "mixed");
    }
}
