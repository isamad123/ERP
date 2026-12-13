using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

internal sealed partial class ParallelRunService
{
    public const string NotReported = "errors.hrm.parallel.not_reported";
    private const int UnexplainedShown = 200;

    private sealed record Tuple(Guid? EmploymentId, string? Key, string Class, bool Accepted, bool IsNet, decimal? Difference, Guid? ComponentId, string? Code);

    /// <summary>
    /// The tolerance report (Build item 5): the head (employees by result, matching percent, total net difference, rows by class), by component, by unit, and the unexplained list. Worked out
    /// live from the current comparison so acceptances show; counts are never pay data, amounts need the salary class (a total only adds the rows the caller may read).
    /// </summary>
    public async Task<PeopleResult> ReportAsync(Guid id, CancellationToken cancellationToken)
    {
        var (run, failure) = await FindAsync(id, ParallelPermissions.Read, "read", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (run!.Status is not (ParallelStatuses.Compared or ParallelStatuses.SignedOff) && !(run.Status == ParallelStatuses.Superseded && run.CompareNo > 0))
        {
            return PeopleResult.Conflict(NotReported, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var visible = await VisibleAsync(run, cancellationToken).ConfigureAwait(false);
        var tuples = await visible.Select(d => new Tuple(d.EmploymentId, d.EmployeeKey, d.Class, d.Accepted, d.IsNet, d.Difference, d.ComponentId, d.ComponentCode)).ToListAsync(cancellationToken).ConfigureAwait(false);

        // Amounts and totals only when the caller may read the difference of every row in view (a partial total would mislead; counts are never pay data).
        var plan = await fields.PlanAsync(ParallelRunDifferenceAccess.Fields, ParallelRunDifferenceAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var readable = await visible.Where(plan.RowsWhere("difference", FieldAccessLevel.ReadOnly)).CountAsync(cancellationToken).ConfigureAwait(false);
        var amountsAllowed = tuples.Count > 0 ? readable == tuples.Count : await CanReadAmountsAsync(run, cancellationToken).ConfigureAwait(false);
        var head = ParallelRules.Summarize([.. tuples.Select(t => (t.EmploymentId, t.Key, t.Class, t.Accepted, t.IsNet, t.Difference))]);

        var byComponent = tuples.Where(t => !t.IsNet && t.Code is not null).GroupBy(t => (t.ComponentId, t.Code)).OrderBy(g => g.Key.Code, StringComparer.Ordinal).Select(g => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["componentId"] = g.Key.ComponentId, ["code"] = g.Key.Code, ["rows"] = g.Count(), ["needAttention"] = g.Count(t => ParallelClasses.NeedsAttention(t.Class)),
            ["unexplained"] = g.Count(t => ParallelClasses.NeedsAttention(t.Class) && !t.Accepted),
            ["totalDifference"] = amountsAllowed ? Money(g.Sum(t => t.Difference ?? 0m)) : null,
        }).ToList();

        var attention = tuples.Where(t => t.EmploymentId is not null && ParallelClasses.NeedsAttention(t.Class) && !t.Accepted).ToList();
        var byUnit = await ByUnitAsync(run, attention, cancellationToken).ConfigureAwait(false);

        var unexplainedRows = await visible.Where(d => !d.Accepted && (d.Class == ParallelClasses.AmountDifference || d.Class == ParallelClasses.OnlyLegacy || d.Class == ParallelClasses.OnlyOurs
                || d.Class == ParallelClasses.Unmapped || d.Class == ParallelClasses.UnmatchedEmployee))
            .OrderBy(d => d.Class).ThenBy(d => d.EmployeeKey).ThenBy(d => d.ComponentCode).ThenBy(d => d.Id).Take(UnexplainedShown).ToListAsync(cancellationToken).ConfigureAwait(false);
        var unexplained = await RowsAsync(run, unexplainedRows, cancellationToken).ConfigureAwait(false);

        var map = await fields.ForAsync(ParallelRunAccess.Fields, "read", run.CompanyId, cancellationToken).ConfigureAwait(false);
        var used = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tolerancePercent"] = run.TolerancePercent };
        if (map.Of("tolerance") >= FieldAccessLevel.ReadOnly)
        {
            used["toleranceAmount"] = run.Tolerance;
        }

        if (amountsAllowed)
        {
            await accessLog.RecordAsync("hrm.parallel_run_differences", run.Id, ["difference"], "view", tuples.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            run = await ViewAsync(run, cancellationToken).ConfigureAwait(false),
            tolerance = used,
            head = new
            {
                employees = head.Employees, matching = head.Matching, withinTolerance = head.WithinTolerance, differing = head.Differing, matchingFraction = head.MatchingFraction,
                totalNetDifference = amountsAllowed ? head.TotalNetDifference : null, unexplained = head.Unexplained, byClass = head.ByClass,
            },
            byComponent,
            byUnit,
            unexplained,
            unexplainedShown = unexplained.Count,
        });
    }

    private async Task<bool> CanReadAmountsAsync(ParallelRun run, CancellationToken cancellationToken) =>
        (await fields.ForAsync(ParallelRunDifferenceAccess.Fields, "read", run.CompanyId, cancellationToken).ConfigureAwait(false)).Of("difference") >= FieldAccessLevel.ReadOnly;

    private async Task<List<Dictionary<string, object?>>> ByUnitAsync(ParallelRun run, List<Tuple> attention, CancellationToken cancellationToken)
    {
        if (attention.Count == 0)
        {
            return [];
        }

        var day = run.PeriodEnd ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var people = attention.Select(t => t.EmploymentId!.Value).Distinct().ToList();
        var units = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => people.Contains(a.EmploymentId) && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .Select(a => new { a.EmploymentId, a.OrgUnitId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var unitOf = units.GroupBy(u => u.EmploymentId).ToDictionary(g => g.Key, g => g.First().OrgUnitId);
        var records = await org.FindAsync(OrgRecordKind.OrgUnit, [.. unitOf.Values.Distinct()], cancellationToken).ConfigureAwait(false);
        var named = records.ToDictionary(r => r.Id);
        return [.. attention.GroupBy(t => unitOf.TryGetValue(t.EmploymentId!.Value, out var u) ? (Guid?)u : null).OrderBy(g => g.Key is { } k && named.TryGetValue(k, out var r) ? r.Code : "~", StringComparer.Ordinal).Select(g =>
        {
            named.TryGetValue(g.Key ?? Guid.Empty, out var record);
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["unitId"] = g.Key, ["code"] = record?.Code, ["name"] = record?.Name, ["employees"] = g.Select(t => t.EmploymentId).Distinct().Count(), ["unexplained"] = g.Count(),
            };
        })];
    }
}
