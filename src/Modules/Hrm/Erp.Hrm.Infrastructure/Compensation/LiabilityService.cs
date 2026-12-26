using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// The liability accruals (slice S1.44b Build item 6; FR-HRM-CMP-07, CMP-04, FR-XM-05, FR-XM-27, GHR-06, CR-100 S1.44b detail, Q3, Q7; D-43: rows and an event, never a ledger of Finance). For a pay period whose regular
/// run is locked, every employee of the period's pay group gets, per liability kind, the liability on the period's last day from the registered <see cref="ILiabilityCalculator"/> (no formula is here, AS-4): the
/// gratuity calculator of S1.37 answers for <c>gratuity</c>, and a kind without a calculator is reported as "rule not configured", never accrued as zero. A row's movement is the liability less the balance before it,
/// so its balance is the liability. The rows only grow (database rule): a recalculation of the newest period writes a reversal of the live row and a new row; an older period is never touched. When rows were written
/// the event <c>hrm.liability.accrued</c> (one per currency, S1.83b) tells Finance the period's movement by kind (S1.45 turns it into an accounting event when the customer uses journals). Amounts are salary-class data, access-logged.
/// </summary>
internal sealed class LiabilityService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IEnumerable<ILiabilityCalculator> calculators) : ILiabilityService
{
    public const string PeriodUnknown = "errors.hrm.liability.period_unknown";
    public const string RunNotLocked = "errors.hrm.liability.run_not_locked";
    public const string KindUnknown = "errors.hrm.liability.kind_unknown";
    public const string RuleNotConfigured = "errors.hrm.liability.rule_not_configured";

    private const int Batch = 100;
    internal static readonly string[] Kinds = [LiabilityRules.KindGratuity, LiabilityRules.KindLeaveEncashment];
    private static readonly string[] FinalRun = ["locked", "paid", "posted", "closed"];
    private static readonly string[] AmountFields = ["balance", "movement"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> RunAsync(LiabilityRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FundPermissions.AccrualsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.PayPeriodId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payPeriodId"] = [PersonService.Required] });
        }

        var kind = request.Kind?.Trim();
        if (kind is not null && !Kinds.Contains(kind))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [KindUnknown] });
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var probe = new LiabilityAccrual { CompanyId = period?.CompanyId ?? Guid.Empty, CurrencyCode = string.Empty };
        if (period is null || !await scope.AllowsAsync(probe, LiabilityAccrualAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await HasLockedRunAsync(period, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(RunNotLocked);
        }

        var result = await AccruePeriodAsync(period, kind, request.Preview == true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: result);
    }

    public async Task<int> AccrueDuePeriodsAsync(CancellationToken cancellationToken)
    {
        // Periods with a locked regular run that hold no accrual yet, plus the newest such period of each pay group: working a period again writes only what changed, so a period that a failed run left
        // half done is finished and the newest one follows its inputs (review M1). Oldest first, so a later period is never measured against an earlier one that is still missing.
        var runs = db.Set<PayRun>().Where(r => r.Kind == "regular" && FinalRun.Contains(r.Status)).Select(r => r.PayPeriodId);
        // A row a settlement or a move to another company released the balance with is no accrual of the month (S1.83b, R-2145; S1.83e, R-2379): either may come before the month's regular run.
        var done = db.Set<LiabilityAccrual>().Where(a => a.Basis.RootElement.GetProperty("status").GetString() != LiabilityRows.SettledStatus
            && a.Basis.RootElement.GetProperty("status").GetString() != MovedLiability.MovedStatus).Select(a => a.PayPeriodId);
        var candidates = await db.Set<PayPeriod>().AsNoTracking().Where(p => runs.Contains(p.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var newest = candidates.GroupBy(p => p.PayGroupId).Select(g => g.OrderByDescending(p => p.EndDate).First().Id).ToHashSet();
        var withRows = (await done.Distinct().ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var periods = candidates.Where(p => !withRows.Contains(p.Id) || newest.Contains(p.Id)).OrderBy(p => p.EndDate).ThenBy(p => p.Id).ToList();
        foreach (var period in periods)
        {
            await AccruePeriodAsync(period, null, preview: false, cancellationToken).ConfigureAwait(false);
        }

        return periods.Count;
    }

    private Task<bool> HasLockedRunAsync(PayPeriod period, CancellationToken ct) =>
        db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == period.Id && r.Kind == "regular" && FinalRun.Contains(r.Status), ct);

    /// <summary>Works out and (unless a preview) writes the accruals of one period; the actor of a job is the system actor.</summary>
    private async Task<object> AccruePeriodAsync(PayPeriod period, string? onlyKind, bool preview, CancellationToken ct)
    {
        var employmentIds = await (from e in db.Set<Employment>().AsNoTracking()
                                   join a in db.Set<EmploymentAssignment>().AsNoTracking() on e.Id equals a.EmploymentId
                                   where e.CompanyId == period.CompanyId && a.PayGroupId == period.PayGroupId && a.ValidFrom <= period.EndDate && (a.ValidTo == null || a.ValidTo > period.EndDate)
                                         && e.JoiningDate <= period.EndDate && (e.Status == "active" || e.Status == "on_notice")
                                   orderby e.Id
                                   select e.Id).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var kinds = onlyKind is null ? Kinds : [onlyKind];
        var summaries = new List<object>();
        foreach (var kind in kinds)
        {
            var calculator = calculators.FirstOrDefault(c => c.Kind == kind);
            int added = 0, corrected = 0, unchanged = 0, missing = 0;
            var items = new List<object>();
            if (calculator is null)
            {
                missing = employmentIds.Count; // Q3: no calculator for the kind: every employee is "rule not configured", nothing is accrued
                items.Add(new { employmentId = (Guid?)null, status = LiabilityRules.StatusRuleMissing, reason = RuleNotConfigured });
            }
            else
            {
                // S1.83b (R-2145): nothing is set aside again for a leaver whose final settlement has settled this kind (they may still be on notice until the last working day).
                var settled = (await LiabilityRows.Settled(db, kind).Where(id => employmentIds.Contains(id)).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
                foreach (var batch in employmentIds.Where(id => !settled.Contains(id)).Chunk(Batch))
                {
                    var counts = await AccrueBatchAsync(period, kind, calculator, batch, preview, items, ct).ConfigureAwait(false);
                    added += counts.Added;
                    corrected += counts.Corrected;
                    unchanged += counts.Unchanged;
                    missing += counts.Missing;
                }
            }

            summaries.Add(new { kind, hasCalculator = calculator is not null, employees = employmentIds.Count, added, corrected, unchanged, notConfigured = missing, items = items.Take(100).ToList() });
        }

        return new { payPeriodId = period.Id, companyId = period.CompanyId, periodEnd = period.EndDate, preview, kinds = summaries };
    }

    private async Task<(int Added, int Corrected, int Unchanged, int Missing)> AccrueBatchAsync(PayPeriod period, string kind, ILiabilityCalculator calculator, Guid[] batch, bool preview, List<object> items, CancellationToken ct)
    {
        int added = 0, corrected = 0, unchanged = 0, missing = 0;
        var groupCurrency = await LiabilityRows.PayGroupCurrencyAsync(db, period.PayGroupId, ct).ConfigureAwait(false);
        // The calculators read through their own contexts; the figures are asked outside the write transaction, the rows are written in one transaction per batch.
        var figures = new Dictionary<Guid, LiabilityFigure>();
        foreach (var id in batch)
        {
            figures[id] = await calculator.CalculateAsync(id, period.EndDate, ct).ConfigureAwait(false);
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            (added, corrected, unchanged, missing) = (0, 0, 0, 0);
            var written = new List<(string Kind, LiabilityWritten Row)>();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var now = clock.UtcNow;
            // Asked again under the lock: a settlement whose run was locked while the figures were worked out has released the balance (S1.83b, R-2145).
            await LiabilityRows.LockAsync(db, batch, ct).ConfigureAwait(false);
            var settled = (await LiabilityRows.Settled(db, kind).Where(id => batch.Contains(id)).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            // The same for somebody whose employment ended meanwhile, by a move to another company for one (S1.83e, R-2379).
            var ended = (await db.Set<Employment>().AsNoTracking().Where(e => batch.Contains(e.Id) && e.Status != "active" && e.Status != "on_notice").Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            foreach (var id in batch.Where(id => !settled.Contains(id) && !ended.Contains(id)))
            {
                var figure = figures[id];
                if (!figure.IsFigure || figure.Amount is null)
                {
                    missing++;
                    items.Add(new { employmentId = id, status = figure.Status, reason = figure.ReasonKey ?? RuleNotConfigured });
                    continue;
                }

                var amount = decimal.Round(figure.Amount.Value, 4, MidpointRounding.AwayFromZero);
                var basis = new { status = figure.Status, amount, asOf = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), detail = figure.Basis };
                var row = await LiabilityRows.SetAsync(db, period, id, kind, amount, figure.CurrencyCode?.Trim(), groupCurrency, basis, preview, now, actor.UserId, ct).ConfigureAwait(false);
                switch (row.Step)
                {
                    case LiabilityStep.Skip:
                        unchanged++;
                        continue;
                    case LiabilityStep.Add:
                        added++;
                        break;
                    default:
                        corrected++;
                        break;
                }

                if (!preview)
                {
                    written.Add((kind, row));
                }
            }

            if (written.Count > 0)
            {
                // In the batch's own transaction (review M1, H2).
                LiabilityRows.Publish(db, period, written, now, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return (added, corrected, unchanged, missing);
    }

    // ----- reads -----

    public async Task<PeopleResult> ListAsync(Guid companyId, Guid? payPeriodId, string? kind, Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.AccrualsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<LiabilityAccrual>().AsNoTracking().Where(a => a.CompanyId == companyId);
        if (payPeriodId is { } p) { query = query.Where(a => a.PayPeriodId == p); }
        if (!string.IsNullOrWhiteSpace(kind)) { query = query.Where(a => a.Kind == kind); }
        if (employmentId is { } e) { query = query.Where(a => a.EmploymentId == e); }
        query = await scope.ApplyAsync(query, LiabilityAccrualAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(a => a.EmploymentId).ThenBy(a => a.Kind).ThenBy(a => a.PayPeriodId).ThenBy(a => a.Seq).Take(1000).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = await fields.PlanAsync(LiabilityAccrualAccess.Fields, LiabilityAccrualAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false);
        var empIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var people = await (from emp in db.Set<Employment>().AsNoTracking()
                            join person in db.Set<Person>().AsNoTracking() on emp.PersonId equals person.Id
                            where empIds.Contains(emp.Id)
                            select new { emp.Id, emp.EmployeeNo, Person = person }).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        var reversed = rows.Where(r => r.ReversesAccrualId != null).Select(r => r.ReversesAccrualId!.Value).ToHashSet();
        var list = new List<Dictionary<string, object?>>();
        var shown = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            people.TryGetValue(r.EmploymentId, out var who);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = r.Id, ["employmentId"] = r.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person), ["payPeriodId"] = r.PayPeriodId,
                ["kind"] = r.Kind, ["seq"] = r.Seq, ["currencyCode"] = r.CurrencyCode, ["reversesAccrualId"] = r.ReversesAccrualId, ["live"] = r.ReversesAccrualId == null && !reversed.Contains(r.Id), ["createdAt"] = r.CreatedAt,
            };
            if (access[i].Of("balance") != FieldAccessLevel.Hidden) { row["balance"] = r.Balance; shown++; }
            if (access[i].Of("movement") != FieldAccessLevel.Hidden) { row["movement"] = r.Movement; shown++; }
            list.Add(row);
        }

        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.liability_accruals", companyId, AmountFields, "view", list.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, accruals = list });
    }

    public async Task<PeopleResult> SummaryAsync(Guid companyId, Guid? payPeriodId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.AccrualsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new LiabilityAccrual { CompanyId = companyId, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, LiabilityAccrualAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var query = db.Set<LiabilityAccrual>().AsNoTracking().Where(a => a.CompanyId == companyId);
        if (payPeriodId is { } p) { query = query.Where(a => a.PayPeriodId == p); }
        var plan = await fields.PlanAsync(LiabilityAccrualAccess.Fields, LiabilityAccrualAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var level = (await plan.ResolveAsync([new LiabilityAccrual { CompanyId = companyId, CurrencyCode = string.Empty }], Source, cancellationToken).ConfigureAwait(false))[0];
        var money = level.Of("balance") != FieldAccessLevel.Hidden && level.Of("movement") != FieldAccessLevel.Hidden;
        var groups = await query.GroupBy(a => new { a.PayPeriodId, a.Kind, a.CurrencyCode }).Select(g => new { g.Key.PayPeriodId, g.Key.Kind, g.Key.CurrencyCode, Movement = g.Sum(a => a.Movement), Rows = g.Count(), People = g.Select(a => a.EmploymentId).Distinct().Count() })
            .OrderBy(g => g.PayPeriodId).ThenBy(g => g.Kind).ToListAsync(cancellationToken).ConfigureAwait(false);
        var periodIds = groups.Select(g => g.PayPeriodId).Distinct().ToList();
        var periods = await db.Set<PayPeriod>().AsNoTracking().Where(x => periodIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        var list = groups.Select(g => (object)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["payPeriodId"] = g.PayPeriodId, ["periodEnd"] = periods.GetValueOrDefault(g.PayPeriodId)?.EndDate, ["kind"] = g.Kind, ["currencyCode"] = g.CurrencyCode, ["rows"] = g.Rows, ["people"] = g.People,
            ["movement"] = money ? g.Movement : null,
        }).ToList();
        if (money && list.Count > 0)
        {
            await accessLog.RecordAsync("hrm.liability_accruals", companyId, AmountFields, "view", list.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, summary = list, kindsWithoutRule = Kinds.Where(k => calculators.All(c => c.Kind != k)).ToList() });
    }
}

/// <summary>
/// The gratuity as a liability (slice S1.44b Build item 6; the S1.37b contract <see cref="IGratuityCalculator"/> is the one answer, ruling Q5 of S1.37): the liability on a date is the gratuity the person has earned
/// by then, or "not entitled" (zero with the reason); a person with no policy or an unreadable one is not accrued and is listed as rule not configured.
/// </summary>
internal sealed class GratuityLiabilityCalculator(IGratuityCalculator gratuity) : ILiabilityCalculator
{
    public string Kind => LiabilityRules.KindGratuity;

    public async Task<LiabilityFigure> CalculateAsync(Guid employmentId, DateOnly asOf, CancellationToken cancellationToken)
    {
        var amount = await gratuity.AmountAsync(new GratuityRequest(employmentId, asOf), cancellationToken).ConfigureAwait(false);
        if (amount is null)
        {
            return new LiabilityFigure(GratuityAmount.RuleMissing, null, null, LiabilityService.RuleNotConfigured, null);
        }

        var basis = string.Join("; ", amount.Steps.Take(20));
        return amount.IsFigure
            ? new LiabilityFigure(amount.Status, amount.Amount ?? 0m, amount.CurrencyCode, amount.ReasonKey, basis)
            : new LiabilityFigure(amount.Status, null, amount.CurrencyCode, amount.ReasonKey ?? LiabilityService.RuleNotConfigured, basis);
    }
}
