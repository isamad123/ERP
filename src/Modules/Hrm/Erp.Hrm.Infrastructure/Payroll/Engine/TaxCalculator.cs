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
/// or the leaver's); the year to date of this employer (every employment of the person in the company) computed from the lines of earlier results of the tax year in runs not cancelled (ruling Q2: never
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
        // The leaving date: the employment's separation date, or the last working day of an accepted separation that is not yet completed (the separation
        // job writes the employment's date only the day after the last working day, after the last run has been calculated; review S1.36a finding 1).
        var separations = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.SeparationDate })
            .ToDictionaryAsync(e => e.Id, e => e.SeparationDate, ct).ConfigureAwait(false);
        var accepted = await db.Set<Separation>().AsNoTracking()
            .Where(x => ids.Contains(x.EmploymentId) && (x.Status == "accepted" || x.Status == "completed") && x.LastWorkingDay != null)
            .Select(x => new { x.EmploymentId, Day = x.LastWorkingDay!.Value }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var x in accepted)
        {
            var known = separations.GetValueOrDefault(x.EmploymentId);
            separations[x.EmploymentId] = known is { } d && d <= x.Day ? d : x.Day;
        }

        var previous = await db.Set<PreviousEmployerIncome>().AsNoTracking().Where(p => ids.Contains(p.EmploymentId) && p.TaxYear == request.TaxYear)
            .GroupBy(p => p.EmploymentId).Select(g => new { Id = g.Key, Income = g.Sum(p => p.TaxableIncome), Tax = g.Sum(p => p.TaxDeducted) })
            .ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        // Only lines a verifier decided as verified count (S1.36b, FR-HRM-PAY-19): a pending or rejected line never does, whatever its declaration's status.
        var credits = await (from d in db.Set<TaxDeclaration>().AsNoTracking()
                             join l in db.Set<TaxDeclarationLine>().AsNoTracking() on d.Id equals l.DeclarationId
                             where ids.Contains(d.EmploymentId) && d.TaxYear == request.TaxYear && l.Status == "verified" && l.VerifiedAmount != null
                             select new { d.EmploymentId, l.Kind, Amount = l.VerifiedAmount!.Value, Units = l.VerifiedUnits }).ToListAsync(ct).ConfigureAwait(false);

        // S1.54d G11, G12 (CR-126 S1.54d detail c, d): the verified elections of the tax year with their earlier years' figures, and the latest recorded taxpayer class.
        var elections = await db.Set<TaxElection>().AsNoTracking()
            .Where(e => ids.Contains(e.EmploymentId) && e.TaxYear == request.TaxYear && e.Status == TaxElections.Verified)
            .Select(e => new { e.Id, e.EmploymentId, e.Kind }).ToListAsync(ct).ConfigureAwait(false);
        var electionIds = elections.Select(e => e.Id).ToList();
        // Review S1.54d finding 1: for an employment with a verified arrears election, each year-to-date line of an earlier tax year keeps the year it relates to, so a later
        // batch of the same year is taxed on top of the batches already paid (a line of a person without one is written as before).
        var arrearsElected = elections.Where(e => e.Kind == TaxElections.ArrearsEarlierYears).Select(e => e.EmploymentId).ToHashSet();
        var yearToDate = await YearToDateAsync(db, request, ids, PayPeriodRules.TaxYearStart(request.TaxYear, group.TaxYearStartMonth), arrearsElected, ct).ConfigureAwait(false);
        var electionYears = electionIds.Count == 0 ? [] : await db.Set<TaxElectionYear>().AsNoTracking().Where(y => electionIds.Contains(y.ElectionId))
            .Select(y => new { y.ElectionId, y.TaxYear, y.TaxableIncome, y.Tax }).ToListAsync(ct).ConfigureAwait(false);
        var classRecords = (await db.Set<TaxpayerClassRecord>().AsNoTracking().Where(r => ids.Contains(r.EmploymentId) && r.TaxYear == request.TaxYear)
                .Select(r => new { r.Id, r.EmploymentId, r.ClassCode, r.Basis, r.CreatedAt }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(r => r.EmploymentId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First());

        var tableCache = new Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?>();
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

                var (ytd, paid, sepIncome, sepTax) = yearToDate.GetValueOrDefault(employmentId, ([], 0, 0m, 0m));
                var prev = previous.GetValueOrDefault(employmentId);

                // S1.54d G12: the latest class record of the tax year (the calculation stops the employee without one when the rule has a class test).
                TaxClassFrozen? frozenClass = rule.TaxpayerClass is not null && classRecords.TryGetValue(employmentId, out var record)
                    ? new TaxClassFrozen(record.Id, record.ClassCode, record.Basis) : null;

                // S1.54d G11: each verified election with its years; an arrears election carries the slab table version in force on each earlier year's first day (the
                // slab table of the employee's class, or the rule's one).
                List<TaxElectionFrozen>? frozenElections = null;
                foreach (var election in elections.Where(e => e.EmploymentId == employmentId).OrderBy(e => e.Kind, StringComparer.Ordinal))
                {
                    var years = new List<TaxElectionYearFrozen>();
                    foreach (var y in electionYears.Where(y => y.ElectionId == election.Id).OrderBy(y => y.TaxYear))
                    {
                        SnapshotTable? slab = null;
                        if (election.Kind == TaxElections.ArrearsEarlierYears)
                        {
                            var code = frozenClass is { } fc && rule.TaxpayerClass?.SlabOf(fc.ClassCode) is { } classSlab ? classSlab : rule.SlabTable;
                            var day = PayPeriodRules.TaxYearStart(y.TaxYear, rule.TaxYearStartMonth);
                            if (!tableCache.TryGetValue((code, day), out var earlierTable))
                            {
                                earlierTable = await TableAsync(request.CompanyId, code, day, ct).ConfigureAwait(false);
                                tableCache[(code, day)] = earlierTable;
                            }

                            slab = earlierTable?.Table;
                        }

                        years.Add(new TaxElectionYearFrozen(y.TaxYear, y.TaxableIncome, y.Tax, slab));
                    }

                    (frozenElections ??= []).Add(new TaxElectionFrozen(election.Id, election.Kind, years));
                }

                return new TaxFrozen(
                    null, null, match.VersionId, match.PolicyCode, rule, request.TaxYear, periods.Count, left, paid, trueUp, ytd,
                    prev?.Income ?? 0m, prev?.Tax ?? 0m,
                    [.. credits.Where(c => c.EmploymentId == employmentId).GroupBy(c => c.Kind, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new TaxCreditAmount(g.Key, g.Sum(c => c.Amount)) { Units = g.Any(c => c.Units is not null) ? g.Sum(c => c.Units ?? 0) : null })],
                    tables,
                    sepIncome,
                    sepTax)
                {
                    Elections = frozenElections,
                    Class = frozenClass,
                };
            }
        }

        return answers;
    }

    public StatutoryOutcome Calculate(StatutoryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var frozen = context.Frozen is { ValueKind: JsonValueKind.Object } element ? element.Deserialize<TaxFrozen>(PaySnapshotCodec.Options) : null;
        var outcome = TaxCalculation.Calculate(frozen, context.Lines, context.PeriodStart, context.OffCycle);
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
    internal static async Task<Dictionary<Guid, (IReadOnlyList<TaxYearToDateLine> Lines, int Paid, decimal SeparateIncome, decimal SeparateTax)>> YearToDateAsync(HrmDbContext db, StatutoryFreezeRequest r, List<Guid> asked, DateOnly yearStart, HashSet<Guid> arrearsElected, CancellationToken ct,
        bool ownMonthOnly = false)
    {
        // The same employer is the company: a person rehired in the same company and tax year keeps the earlier employment's year to date (review S1.36a
        // finding 2); another company is a previous employer (S1.36b records it).
        var persons = await db.Set<Employment>().AsNoTracking().Where(e => asked.Contains(e.Id)).Select(e => new { e.Id, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var personIds = persons.Select(p => p.PersonId).Distinct().ToList();
        var related = await db.Set<Employment>().AsNoTracking().Where(e => personIds.Contains(e.PersonId) && e.CompanyId == r.CompanyId)
            .Select(e => new { e.Id, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var ids = related.Select(e => e.Id).ToList();
        var personOf = related.ToDictionary(e => e.Id, e => e.PersonId);
        var rows = await (from res in db.Set<PayResult>().AsNoTracking()
                          join run in db.Set<PayRun>().AsNoTracking() on res.PayRunId equals run.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on res.PayPeriodId equals p.Id
                          join l in db.Set<PayResultLine>().AsNoTracking() on res.Id equals l.ResultId
                          join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                          where ids.Contains(res.EmploymentId) && res.TaxYear == r.TaxYear && run.Id != r.PayRunId && run.Status != "cancelled"
                                && !PayRunKinds.NotIncome.Contains(run.Kind) // S1.62b review finding 6: a release pays a held result, which already counts (R-736); S1.82a: an early payment is counted by the regular run
                                && (p.StartDate < r.PeriodStart || (p.Id == r.PayPeriodId && Final.Contains(run.Status)))
                                && !db.Set<PayResultReversal>().Any(v => v.ResultId == res.Id) // S1.39b: a reversed result paid nothing (FR-XM-27; R-238)
                          select new { res.EmploymentId, ResultId = res.Id, res.PayPeriodId, p.StartDate, p.EndDate, l.ComponentId, c.Kind, l.Amount, l.PeriodStart, res.SeparateTaxedIncome, res.SeparateTax })
            .ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var componentIds = rows.Select(x => x.ComponentId).Distinct().ToList();
        var versions = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.ValidTo, v.StatutoryFlags, v.TaxTreatment }).ToListAsync(ct).ConfigureAwait(false);
        (IReadOnlyList<string> Flags, string? Irregular) VersionOn(Guid component, DateOnly day)
        {
            var v = versions.Where(x => x.ComponentId == component && x.ValidFrom <= day && (x.ValidTo == null || x.ValidTo > day)).OrderByDescending(x => x.ValidFrom).FirstOrDefault();
            return v is null
                ? ([], null)
                : ([.. v.StatutoryFlags.RootElement.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.True).Select(f => f.Name).Order(StringComparer.Ordinal)],
                   string.IsNullOrEmpty(v.TaxTreatment) ? null : v.TaxTreatment);
        }

        var byPerson = rows.GroupBy(x => personOf[x.EmploymentId]).ToDictionary(g => g.Key, g => g.ToList());
        var answer = new Dictionary<Guid, (IReadOnlyList<TaxYearToDateLine> Lines, int Paid, decimal SeparateIncome, decimal SeparateTax)>();
        foreach (var p in persons.Where(p => byPerson.ContainsKey(p.PersonId)))
        {
            var g = ownMonthOnly ? [.. byPerson[p.PersonId].Where(x => x.EmploymentId == p.Id || x.PayPeriodId != r.PayPeriodId)] : byPerson[p.PersonId];
            if (g.Count == 0)
            {
                continue;
            }

            // Lines by kind, flags and irregular kind of the component version then, and whether they are arrears of an earlier tax year (S1.36b).
            var elected = arrearsElected.Contains(p.Id);
            IReadOnlyList<TaxYearToDateLine> lines = [.. g.Select(x => (x.Kind, Version: VersionOn(x.ComponentId, x.EndDate), x.Amount, EarlierYear: x.PeriodStart is { } ps && ps < yearStart, Arrears: x.PeriodStart is { } pa && pa < x.StartDate,
                    RelatesTo: elected && x.PeriodStart is { } pr && pr < yearStart ? TaxElections.TaxYearOf(pr, yearStart.Month) : (int?)null))
                .GroupBy(x => (x.Kind, Key: string.Join(',', x.Version.Flags), x.Version.Irregular, x.EarlierYear, x.Arrears, x.RelatesTo))
                .OrderBy(x => x.Key.Kind, StringComparer.Ordinal).ThenBy(x => x.Key.Key, StringComparer.Ordinal)
                .ThenBy(x => x.Key.Irregular, StringComparer.Ordinal).ThenBy(x => x.Key.EarlierYear).ThenBy(x => x.Key.Arrears).ThenBy(x => x.Key.RelatesTo)
                .Select(x => new TaxYearToDateLine(x.Key.Kind, x.First().Version.Flags, x.Sum(y => y.Amount), x.Key.Irregular, x.Key.EarlierYear, x.Key.Arrears) { RelatesTo = x.Key.RelatesTo })];
            var results = g.GroupBy(x => x.ResultId).Select(x => x.First()).ToList();
            answer[p.Id] = (lines, g.Where(x => x.StartDate < r.PeriodStart).Select(x => x.PayPeriodId).Distinct().Count(),
                results.Sum(x => x.SeparateTaxedIncome), results.Sum(x => x.SeparateTax));
        }

        return answer;
    }

    /// <summary>The version of a table in force on the day, the company's own before the tenant-wide one, with its rows (null when none).</summary>
    private Task<FrozenStatutoryTable?> TableAsync(Guid company, string code, DateOnly on, CancellationToken ct) => StatutoryTableReader.InForceAsync(db, company, code, on, ct);

    /// <summary>A given table version with its rows, as the snapshot keeps it (the tax preview's substitution, S1.36b).</summary>
    internal static async Task<FrozenStatutoryTable> VersionAsync(HrmDbContext db, StatutoryTable head, CancellationToken ct)
    {
        var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(x => x.TableId == head.Id).OrderBy(x => x.Seq).ToListAsync(ct).ConfigureAwait(false);
        var currencies = rows.Select(x => x.CurrencyCode).Where(c => c is not null).Distinct().ToList();
        return new FrozenStatutoryTable(
            new SnapshotTable(head.Code, head.Id, head.ValidFrom, head.Kind, [.. rows.Select(x => new SnapshotTableRow(x.Seq, x.LowerBound, x.UpperBound, x.FixedAmount, x.Rate, x.Key))]),
            currencies.Count == 0 ? null : currencies.Count == 1 ? currencies[0] : "mixed");
    }
}
