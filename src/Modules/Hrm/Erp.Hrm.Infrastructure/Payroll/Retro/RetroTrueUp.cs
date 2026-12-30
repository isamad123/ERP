using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>The cause a retroactive difference is written for (<c>hrm.retro_adjustments.cause_type</c> and <c>cause_id</c>; <see cref="RetroRules.Causes"/>).</summary>
internal sealed record RetroCause(string Type, Guid? Id);

/// <summary>
/// One locked period worked out again: the period and the run that paid it, the differences still owed per component, the problems that stopped it (the original
/// or the what-if incomplete) and the what-if's trace steps of the components with a difference (the drill-down, salary class).
/// </summary>
internal sealed record RetroPeriodOutcome(
    Guid PayPeriodId, Guid RunId, string RunNo, DateOnly Start, DateOnly End, IReadOnlyList<RetroDifference> Differences, IReadOnlyList<PayProblem> Problems, IReadOnlyList<PayTraceStep> Steps);

/// <summary>What a true-up found for one employment: each locked period worked out and how many adjustments it wrote.</summary>
internal sealed record RetroOutcome(Guid EmploymentId, IReadOnlyList<RetroPeriodOutcome> Periods, int Written);

/// <summary>
/// The retroactive true-up of one employment (slice S1.39a Build item 1, ruling Q1; FR-HRM-PAY-06, -16, -33, FR-XM-05, FR-XM-26). For each pay period whose regular run
/// paid the employee and is final (locked, paid, posted or closed), from a date (or one period): the stored snapshot of the employee in that run is calculated again by
/// today's engine as it was frozen, and again with the facts as they stand now put in place: the compensation rows of the period, the employment's days and
/// assignments, and the corrected days of every decided attendance or leave adjustment of the period (<see cref="RetroRules.WhatIf"/>). The difference per component, less
/// what earlier adjustments of the period carry, is written as one pending <c>hrm.retro_adjustments</c> row each, for the cause (nothing for no difference); nothing is
/// written to the original run (its rows are locked by the database). Working it out again for any later cause gives only what is still owed, so a cause processed
/// twice writes nothing the second time. A period whose result was reversed is compared with the payslip that stands (S1.83b, R-2143, FR-XM-27): the correction run's result, by its own snapshot; while
/// none stands, nothing of the period is owed as a difference, so what earlier adjustments carry is taken back; the correction run pays it, and its lock works out what that run could not pay (a corrected day). True-ups of one employment are taken one at a time (an advisory lock in the caller's transaction).
/// </summary>
internal sealed class RetroTrueUp(HrmDbContext db, IReadOnlyList<IStatutoryCalculator> calculators)
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];
    private static readonly string[] Decided = ["approved", "applied"];

    /// <summary>
    /// Works out the employment's locked periods from <paramref name="fromDate"/> (or only <paramref name="onlyPeriodId"/>); with <paramref name="write"/> the differences are
    /// written for <paramref name="cause"/> and <c>hrm.pay.retro_calculated</c> is raised when any was. <paramref name="adjust"/> changes the facts of a period before the
    /// what-if (the preview of a proposed revision); null keeps them as they stand.
    /// </summary>
    public async Task<RetroOutcome> RunAsync(
        Guid employmentId, DateOnly fromDate, Guid? onlyPeriodId, RetroCause cause, Guid actor, DateTimeOffset now, bool write,
        Func<PayPeriod, RetroFacts, RetroFacts>? adjust, CancellationToken ct, IReadOnlyCollection<Guid>? onlyRuns = null)
    {
        ArgumentNullException.ThrowIfNull(cause);
        var runFilter = onlyRuns?.ToList();
        if (write)
        {
            var key = "hrm.retro:" + employmentId.ToString("D");
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({key}, 0))", ct).ConfigureAwait(false);
        }

        var originals = await (from x in db.Set<PayResult>().AsNoTracking()
                               join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                               join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                               join e in db.Set<PayRunEmployee>().AsNoTracking() on new { Run = r.Id, Employment = x.EmploymentId } equals new { Run = e.PayRunId, Employment = e.EmploymentId }
                               where x.EmploymentId == employmentId && r.Kind == "regular" && Final.Contains(r.Status)
                                     && (onlyPeriodId == null ? p.EndDate >= fromDate : p.Id == onlyPeriodId)
                                     && (runFilter == null || runFilter.Contains(r.Id))
                               orderby p.StartDate, r.Id
                               select new { Period = p, Run = r, Employee = e, Reversed = db.Set<PayResultReversal>().Any(v => v.ResultId == x.Id) })
            .ToListAsync(ct).ConfigureAwait(false);

        var periods = new List<RetroPeriodOutcome>();
        var written = 0;
        foreach (var o in originals)
        {
            var standing = o.Reversed ? await CorrectionAsync(employmentId, o.Period, ct).ConfigureAwait(false) : (o.Run, o.Employee);
            if (runFilter is not null && standing is { } s && !runFilter.Contains(s.Run.Id))
            {
                continue; // the preview's caller may not read the result that stands
            }

            var outcome = standing is { } paid
                ? await PeriodAsync(employmentId, o.Period, paid.Run, paid.Employee, adjust, ct).ConfigureAwait(false)
                : await UnpaidAsync(employmentId, o.Period, o.Run, ct).ConfigureAwait(false);
            periods.Add(outcome);
            if (!write || outcome.Problems.Count > 0)
            {
                continue;
            }

            foreach (var d in outcome.Differences)
            {
                db.Add(new RetroAdjustment
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = o.Run.CompanyId,
                    EmploymentId = employmentId,
                    OriginalRunId = outcome.RunId,
                    OriginalPayPeriodId = o.Period.Id,
                    CauseType = cause.Type,
                    CauseId = cause.Id,
                    ComponentId = d.ComponentId,
                    Amount = d.Amount,
                    CurrencyCode = o.Run.CurrencyCode,
                    Status = "pending",
                    CreatedAt = now,
                    CreatedBy = actor,
                    UpdatedAt = now,
                    UpdatedBy = actor,
                    RowVersion = 1,
                });
                written++;
            }
        }

        if (write && periods.Count > 0 && (written > 0 || periods.Any(p => p.Problems.Count > 0)))
        {
            var company = originals[0].Run.CompanyId;
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now),
                OccurredAt = now,
                EventType = RetroEvents.Calculated,
                AggregateType = RetroEvents.AggregateType,
                AggregateId = employmentId,
                Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
                {
                    ["employmentId"] = employmentId,
                    ["companyId"] = company,
                    ["causeType"] = cause.Type,
                    ["causeId"] = cause.Id,
                    ["payPeriodIds"] = periods.Select(p => p.PayPeriodId).ToList(),
                    ["adjustments"] = written,
                    ["incomplete"] = periods.Count(p => p.Problems.Count > 0),
                }, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
            });
        }

        // Review S1.39a finding 3: a period that could not be worked out is told to payroll (keys and counts only), so the cause is fixed and the job run again.
        if (write && periods.Any(p => p.Problems.Count > 0))
        {
            var employeeNo = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var failed = periods.Where(p => p.Problems.Count > 0).ToList();
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now),
                OccurredAt = now,
                EventType = RetroEvents.Incomplete,
                AggregateType = RetroEvents.AggregateType,
                AggregateId = employmentId,
                Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
                {
                    ["employment_id"] = employmentId,
                    ["employee_no"] = employeeNo,
                    ["company_id"] = originals[0].Run.CompanyId,
                    ["cause_type"] = cause.Type,
                    ["periods"] = failed.Count.ToString(CultureInfo.InvariantCulture),
                    ["problems"] = string.Join(", ", failed.SelectMany(p => p.Problems).Select(x => x.Key).Distinct()),
                    ["link"] = $"/people/employees/{employmentId}",
                }),
                Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
            });
        }

        if (write)
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return new RetroOutcome(employmentId, periods, written);
    }

    /// <summary>
    /// What pays a period whose regular result was reversed (R-2143): the final correction run's result that pays the period in full and was not reversed itself; null while the period waits for its
    /// correction run.
    /// </summary>
    private async Task<(PayRun Run, PayRunEmployee Employee)?> CorrectionAsync(Guid employmentId, PayPeriod period, CancellationToken ct)
    {
        var corrections = await (from x in db.Set<PayResult>().AsNoTracking()
                                 join r in db.Set<PayRun>().AsNoTracking() on x.PayRunId equals r.Id
                                 join e in db.Set<PayRunEmployee>().AsNoTracking() on new { Run = r.Id, Employment = x.EmploymentId } equals new { Run = e.PayRunId, Employment = e.EmploymentId }
                                 where x.EmploymentId == employmentId && x.PayPeriodId == period.Id && r.Kind == PayRunKinds.Correction && Final.Contains(r.Status) && x.CorrectsResultId != null
                                       && !db.Set<PayResultReversal>().Any(v => v.ResultId == x.Id)
                                 orderby x.CreatedAt descending
                                 select new { Run = r, Employee = e }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var c in corrections)
        {
            // A correction of a bonus only gives back its inputs; the one that pays the month has a full snapshot.
            if (c.Employee.Snapshot.RootElement.ValueKind == JsonValueKind.Object && !PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(c.Employee.Snapshot)).InputsOnly)
            {
                return (c.Run, c.Employee);
            }
        }

        return null;
    }

    /// <summary>A reversed period no run has paid again yet: whatever earlier adjustments of it carry (pending or applied) is taken back; its correction run pays the whole month.</summary>
    private async Task<RetroPeriodOutcome> UnpaidAsync(Guid employmentId, PayPeriod period, PayRun regular, CancellationToken ct)
    {
        var carried = await (from a in db.Set<RetroAdjustment>().AsNoTracking()
                             join c in db.Set<PayComponent>().AsNoTracking() on a.ComponentId equals c.Id
                             where a.EmploymentId == employmentId && a.OriginalPayPeriodId == period.Id && (a.Status == "pending" || a.Status == "applied")
                             group a.Amount by new { c.Id, c.Code, c.Kind } into g
                             select new { g.Key.Id, g.Key.Code, g.Key.Kind, Amount = g.Sum() }).ToListAsync(ct).ConfigureAwait(false);
        return new RetroPeriodOutcome(period.Id, regular.Id, regular.RunNo, period.StartDate, period.EndDate,
            [.. carried.Where(c => c.Amount != 0m).OrderBy(c => c.Code, StringComparer.Ordinal).Select(c => new RetroDifference(c.Id, c.Code, c.Kind, 0m, 0m, c.Amount, -c.Amount))], [], []);
    }

    private async Task<RetroPeriodOutcome> PeriodAsync(Guid employmentId, PayPeriod period, PayRun run, PayRunEmployee employee, Func<PayPeriod, RetroFacts, RetroFacts>? adjust, CancellationToken ct)
    {
        if (employee.Snapshot.RootElement.ValueKind != JsonValueKind.Object || employee.Status == "excluded")
        {
            return new RetroPeriodOutcome(period.Id, run.Id, run.RunNo, period.StartDate, period.EndDate, [], [new PayProblem(RetroRules.NoSnapshot)], []);
        }

        var original = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(employee.Snapshot));
        var frozen = original.Rates ?? [];
        var facts = await PaySnapshotBuilder.FactsAsync(db, run.CompanyId, run.PayGroupId, employmentId, period.StartDate, period.EndDate, ct).ConfigureAwait(false);
        facts = facts with
        {
            Days = await DaysAsync(employmentId, period.Id, ct).ConfigureAwait(false),
            Lateness = (await PenaltyCorrections.LeftAsync(db, employmentId, period.StartDate, period.EndDate, null, ct).ConfigureAwait(false)).ToDictionary(l => l.Penalty.Id, l => l.MinutesLeft),
        };
        if (adjust is not null)
        {
            facts = adjust(period, facts);
        }

        var (whatIfSnapshot, factProblems) = RetroRules.WhatIf(original, facts);

        // S1.75b (review M3, R-2182): a salary moved to another currency for a month already paid needs a rate the run never froze: the period's approved one, once there is one. A rate the run
        // was calculated with is kept.
        var lacking = whatIfSnapshot.Compensation.Select(c => c.CurrencyCode).Where(c => c != run.CurrencyCode && frozen.All(r => r.FromCurrency != c)).Distinct(StringComparer.Ordinal).ToList();
        if (lacking.Count > 0 && await PeriodRates.InForceAsync(db, period.Id, run.CurrencyCode, lacking, ct).ConfigureAwait(false) is { Count: > 0 } approved)
        {
            whatIfSnapshot = whatIfSnapshot with { Rates = [.. frozen.Concat(approved).OrderBy(r => r.FromCurrency, StringComparer.Ordinal)] };
        }

        var paid = PayEngine.Calculate(RetroRules.Current(original), calculators);
        var whatIf = PayEngine.Calculate(whatIfSnapshot, calculators);
        var problems = new List<PayProblem>(factProblems);
        if (!paid.Complete || !whatIf.Complete)
        {
            problems.Add(new PayProblem(RetroRules.Incomplete));
            problems.AddRange(paid.Problems.Concat(whatIf.Problems).Distinct());
        }

        var adjusted = await db.Set<RetroAdjustment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.OriginalPayPeriodId == period.Id && (a.Status == "pending" || a.Status == "applied"))
            .GroupBy(a => a.ComponentId).Select(g => new { g.Key, Amount = g.Sum(a => a.Amount) })
            .ToDictionaryAsync(g => g.Key, g => g.Amount, ct).ConfigureAwait(false);
        var differences = problems.Count > 0 ? [] : RetroRules.Differences(paid, whatIf, adjusted, whatIfSnapshot.Components);
        var codes = differences.Select(d => d.Code).ToHashSet(StringComparer.Ordinal);
        return new RetroPeriodOutcome(period.Id, run.Id, run.RunNo, period.StartDate, period.EndDate, differences, problems,
            [.. whatIf.Trace.Where(t => t.Component is { } c && codes.Contains(c))]);
    }

    /// <summary>
    /// The corrected days of the period: the newest decided (approved or applied) attendance or leave adjustment of each date of the locked period (S1.31: a date
    /// corrected again starts from its newest correction), with the overtime rate of the date's overtime entry for a day the lock had no payable overtime on.
    /// </summary>
    private async Task<IReadOnlyList<RetroDay>> DaysAsync(Guid employmentId, Guid payPeriodId, CancellationToken ct)
    {
        var summaries = await (from a in db.Set<AttendanceAdjustment>().AsNoTracking()
                               join ap in db.Set<AttendancePeriod>().AsNoTracking() on a.PeriodId equals ap.Id
                               where a.EmploymentId == employmentId && ap.PayPeriodId == payPeriodId && Decided.Contains(a.Status)
                                     && a.Kind != AttendanceLockRules.PenaltyWaiver // it changes no day (G7, R-3761)
                               orderby a.CreatedAt, a.Id
                               select a.NewSummary).ToListAsync(ct).ConfigureAwait(false);
        if (summaries.Count == 0)
        {
            return [];
        }

        var corrected = new SortedDictionary<DateOnly, AdjustedDaySummaryOf>();
        foreach (var summary in summaries)
        {
            foreach (var (date, day) in AttendanceLockRules.FromJson(summary))
            {
                corrected[date] = new AdjustedDaySummaryOf(day.Result, day.WorkedMinutes, day.OvertimeMinutes, day.UnpaidLeave);
            }
        }

        var dates = corrected.Keys.ToList();
        var rates = await db.Set<OvertimeEntry>().AsNoTracking().Where(x => x.EmploymentId == employmentId && dates.Contains(x.WorkDate))
            .OrderBy(x => x.CreatedAt).Select(x => new { x.WorkDate, x.RateMultiplier }).ToListAsync(ct).ConfigureAwait(false);
        return [.. corrected.Select(kv => new RetroDay(kv.Key, kv.Value.Result, kv.Value.WorkedMinutes, kv.Value.OvertimeMinutes, kv.Value.UnpaidLeave,
            rates.LastOrDefault(r => r.WorkDate == kv.Key)?.RateMultiplier))];
    }

    private sealed record AdjustedDaySummaryOf(string? Result, int WorkedMinutes, int OvertimeMinutes, decimal UnpaidLeave);

    /// <summary>A date as ISO text.</summary>
    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
