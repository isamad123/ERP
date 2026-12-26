using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>One component of one employee in the two runs: the sum of its result lines in each (zero when the run has none).</summary>
internal sealed record VarianceComponent(Guid ComponentId, string Code, string Kind, decimal Current, decimal Previous);

/// <summary>
/// One employee in the two runs: the result ids, gross and net of each (zero when not in that run) and the components of either. S1.82a (R-2177): the nets are those before "already paid", and its
/// components are left out, so an early payment alone is no change; <see cref="AlreadyPaid"/> and <see cref="PreviousAlreadyPaid"/> say how much that was.
/// </summary>
internal sealed record VarianceEmployee(
    Guid EmploymentId, Guid? ResultId, Guid? PreviousResultId, decimal Gross, decimal PreviousGross, decimal Net, decimal PreviousNet, IReadOnlyList<VarianceComponent> Components)
{
    public decimal AlreadyPaid { get; init; }

    public decimal PreviousAlreadyPaid { get; init; }

    public bool InCurrent => ResultId is not null;

    public bool InPrevious => PreviousResultId is not null;

    public decimal NetDifference => Net - PreviousNet;
}

/// <summary>
/// Reads the comparison of a run with an earlier one (slice S1.38a Build items 1, 3 and 4; FR-HRM-PAY-11, -12): the baseline is the previous regular run of the
/// pay group that is locked or later (ruling Q8), or a locked or later run the user names. Amounts come from the saved results and lines of both runs only.
/// </summary>
internal sealed class PayVarianceReader(HrmDbContext db)
{
    /// <summary>The statuses of a run whose results are final: a comparison run is one of these (ruling Q8).</summary>
    public static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    /// <summary>The previous run of the same kind (S1.39b: an off-cycle run is compared with one of its own kind) of the run's pay group whose period ends before this period starts and whose results are final; null when none.</summary>
    public async Task<PayRun?> BaselineAsync(PayRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        var start = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == run.PayPeriodId).Select(p => p.StartDate).FirstAsync(ct).ConfigureAwait(false);
        return await (from r in db.Set<PayRun>().AsNoTracking()
                      join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                      where r.PayGroupId == run.PayGroupId && r.Kind == run.Kind && r.Id != run.Id && Final.Contains(r.Status) && p.EndDate < start
                      orderby p.EndDate descending, r.Id descending
                      select r).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every employee with a result in either run (only those listed when given), with their components.</summary>
    public async Task<List<VarianceEmployee>> CompareAsync(Guid runId, Guid baselineId, IReadOnlyCollection<Guid>? only, CancellationToken ct)
    {
        var results = db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == runId || r.PayRunId == baselineId);
        if (only is not null)
        {
            var ids = only.ToList();
            results = results.Where(r => ids.Contains(r.EmploymentId));
        }

        var rows = await results.Select(r => new { r.Id, r.PayRunId, r.EmploymentId, r.Gross, r.Net }).ToListAsync(ct).ConfigureAwait(false);
        // The lines through the two runs' results (S1.52b, R-525: a list of every result's key, 100,000 of them at 50,000 employees, made PostgreSQL read
        // every line of the history).
        var sums = await (from l in db.Set<PayResultLine>().AsNoTracking()
                          join r in results on l.ResultId equals r.Id
                          group l by new { l.ResultId, l.ComponentId } into g
                          select new { g.Key.ResultId, g.Key.ComponentId, Amount = g.Sum(x => x.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        var componentIds = sums.Select(s => s.ComponentId).Distinct().ToList();
        var components = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => (c.Code, c.Kind, c.PayslipOrder), ct).ConfigureAwait(false);
        var linesOf = sums.GroupBy(s => s.ResultId).ToDictionary(g => g.Key, g => g.ToDictionary(x => x.ComponentId, x => x.Amount));

        var early = await EarlySalary.EarlySalaryLedger.LinesByRunsAsync(db, [runId, baselineId], ct).ConfigureAwait(false);
        (Guid ComponentId, decimal Amount)[] EarlyOf(Guid? result) => result is { } id && early.TryGetValue(id, out var own) ? own : [];
        var list = new List<VarianceEmployee>();
        foreach (var employee in rows.GroupBy(r => r.EmploymentId))
        {
            var current = employee.FirstOrDefault(r => r.PayRunId == runId);
            var previous = employee.FirstOrDefault(r => r.PayRunId == baselineId);
            var now = current is null ? [] : linesOf.GetValueOrDefault(current.Id) ?? [];
            var before = previous is null ? [] : linesOf.GetValueOrDefault(previous.Id) ?? [];
            var (mine, earlier) = (EarlyOf(current?.Id), EarlyOf(previous?.Id));
            var apart = mine.Concat(earlier).Select(e => e.ComponentId).ToHashSet();
            var (paid, paidBefore) = (mine.Sum(e => e.Amount), earlier.Sum(e => e.Amount));
            var lines = now.Keys.Union(before.Keys).Where(id => !apart.Contains(id))
                .Select(id => new VarianceComponent(id, components[id].Code, components[id].Kind, now.GetValueOrDefault(id), before.GetValueOrDefault(id)))
                .OrderBy(c => components[c.ComponentId].PayslipOrder).ThenBy(c => c.Code, StringComparer.Ordinal).ToList();
            list.Add(new VarianceEmployee(employee.Key, current?.Id, previous?.Id, current?.Gross ?? 0m, previous?.Gross ?? 0m, (current?.Net ?? 0m) + paid, (previous?.Net ?? 0m) + paidBefore, lines)
            {
                AlreadyPaid = paid, PreviousAlreadyPaid = paidBefore,
            });
        }

        return list;
    }

    /// <summary>The stored snapshots of the listed employees in a run (ids that have none are left out).</summary>
    public async Task<Dictionary<Guid, PaySnapshot>> SnapshotsAsync(Guid runId, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.ToList();
        var stored = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == runId && ids.Contains(e.EmploymentId))
            .Select(e => new { e.EmploymentId, e.Snapshot }).ToListAsync(ct).ConfigureAwait(false);
        return stored.ToDictionary(s => s.EmploymentId, s => PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(s.Snapshot)));
    }

    /// <summary>Whether a component is worked out by a statutory calculator in the snapshot (any version in force has the pack's statutory flag).</summary>
    public static bool Statutory(Guid componentId, PaySnapshot? current, PaySnapshot? previous) =>
        new[] { current, previous }.Any(s => s?.Components.FirstOrDefault(c => c.ComponentId == componentId)?.Versions.Any(v => v.IsStatutory) == true);

    /// <summary>The causes of each listed employee's change, from both snapshots and the statutory components among their changed lines.</summary>
    public async Task<Dictionary<Guid, (IReadOnlyList<string> Causes, Dictionary<Guid, string?> Components)>> CausesAsync(Guid runId, Guid baselineId, IReadOnlyList<VarianceEmployee> employees, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employees);
        var ids = employees.Select(e => e.EmploymentId).ToList();
        var current = await SnapshotsAsync(runId, ids, ct).ConfigureAwait(false);
        var previous = await SnapshotsAsync(baselineId, ids, ct).ConfigureAwait(false);
        var map = new Dictionary<Guid, (IReadOnlyList<string>, Dictionary<Guid, string?>)>();
        foreach (var e in employees)
        {
            var now = e.InCurrent ? current.GetValueOrDefault(e.EmploymentId) : null;
            var before = e.InPrevious ? previous.GetValueOrDefault(e.EmploymentId) : null;
            var changed = e.Components.Where(c => c.Current != c.Previous).ToList();
            var causes = PayVarianceRules.Causes(before, now, changed.Any(c => Statutory(c.ComponentId, now, before)));
            map[e.EmploymentId] = (causes, changed.ToDictionary(c => c.ComponentId, c => PayVarianceRules.ComponentCause(c.ComponentId, Statutory(c.ComponentId, now, before), before, now, causes)));
        }

        return map;
    }
}
