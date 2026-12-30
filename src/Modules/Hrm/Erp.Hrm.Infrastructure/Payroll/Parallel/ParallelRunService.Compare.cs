using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

internal sealed partial class ParallelRunService
{
    private const int ResultPage = 500;
    private const int InsertEvery = 2_000;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Works the comparison out (Build item 3): our run's results come through the results service (the caller's permission, data scope and salary class); the comparison is refused
    /// unless the caller sees every result of the run (a partial comparison would call people missing who are only out of scope) and has the salary class (amounts are needed to compare).
    /// The differences of this comparison number are written in one transaction; earlier numbers stay as history and acceptances carry over for an unchanged pair of amounts.
    /// </summary>
    public async Task<PeopleResult> CompareAsync(Guid id, CancellationToken cancellationToken)
    {
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (run!.Status is not (ParallelStatuses.Imported or ParallelStatuses.Compared))
        {
            return PeopleResult.Conflict(NotComparable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        if (ParallelRules.CheckTolerance(run.Tolerance, run.TolerancePercent) is { } toleranceProblem)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["tolerance"] = [toleranceProblem] });
        }

        var company = new SettingContext(run.CompanyId, null);
        var unit = (await settings.GetAsync(HrmSettingKeys.HrmParallelRoundingUnit, company, cancellationToken).ConfigureAwait(false)).Value;
        decimal? rounding = unit.ValueKind == JsonValueKind.Number && unit.TryGetDecimal(out var u) && u > 0m ? u : null;
        var tolerance = new ParallelTolerance(run.Tolerance!.Value, run.TolerancePercent!.Value, rounding);

        // Our side: through the results service, page by page.
        var ours = new Dictionary<Guid, (string No, Dictionary<Guid, decimal> Components, decimal Net)>();
        var seen = 0;
        for (var offset = 0; ; offset += ResultPage)
        {
            var page = await runs.ResultsAsync(run.PayRunId, null, ResultPage, offset, null, cancellationToken).ConfigureAwait(false);
            if (page.Outcome != PeopleOutcome.Done)
            {
                return page;
            }

            var node = JsonSerializer.SerializeToNode(page.Body, Web)!.AsObject();
            foreach (var item in node["items"]!.AsArray().Select(i => i!.AsObject()))
            {
                seen++;
                var employment = item["employmentId"]!.GetValue<Guid>();
                if (item["net"] is null)
                {
                    return PeopleResult.Conflict(SalaryClassRequired);
                }

                if (!ours.TryGetValue(employment, out var mine))
                {
                    mine = (item["employeeNo"]?.GetValue<string>() ?? string.Empty, new Dictionary<Guid, decimal>(), 0m);
                }

                var components = mine.Components;
                foreach (var line in item["lines"]!.AsArray().Select(l => l!.AsObject()))
                {
                    if (line["amount"] is null)
                    {
                        return PeopleResult.Conflict(SalaryClassRequired);
                    }

                    var component = line["componentId"]!.GetValue<Guid>();
                    components[component] = components.GetValueOrDefault(component) + line["amount"]!.GetValue<decimal>();
                }

                ours[employment] = (mine.No, components, mine.Net + item["net"]!.GetValue<decimal>());
            }

            if (node["more"]?.GetValue<bool>() != true)
            {
                break;
            }
        }

        var existing = await db.Set<PayResult>().AsNoTracking().CountAsync(r => r.PayRunId == run.PayRunId, cancellationToken).ConfigureAwait(false);
        if (seen != existing)
        {
            return PeopleResult.Conflict(ScopeIncomplete, new Dictionary<string, object?> { ["visible"] = seen, ["total"] = existing });
        }

        // The legacy side with the mappings of today (the lines are fixed evidence; mapping a code later changes the comparison, never the lines).
        var day = run.PeriodEnd ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var mappings = await matcher.LoadAsync(run.CompanyId, day, cancellationToken).ConfigureAwait(false);
        var lines = await db.Set<ParallelRunLine>().AsNoTracking().Where(l => l.ParallelRunId == run.Id).OrderBy(l => l.RowNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await matcher.EmploymentsAsync(run.CompanyId, [.. lines.Select(l => l.LegacyEmployeeNo)], mappings, cancellationToken).ConfigureAwait(false);
        var legacy = new List<ParallelLegacyLine>(lines.Count);
        foreach (var l in lines)
        {
            var found = mappings.Components.TryGetValue(ParallelMatcher.Normal(l.ComponentCode), out var target);
            legacy.Add(new ParallelLegacyLine(l.RowNo ?? 0, l.LegacyEmployeeNo, people.GetValueOrDefault(ParallelMatcher.Normal(l.LegacyEmployeeNo)), l.ComponentCode, found ? target.ComponentId : null,
                found && target.IsNet, found, l.LegacyAmount ?? 0m));
        }

        var codes = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == run.CompanyId).ToDictionaryAsync(c => c.Id, c => c.Code, cancellationToken).ConfigureAwait(false);
        var employmentIds = ours.Keys.Union(legacy.Where(l => l.EmploymentId is not null).Select(l => l.EmploymentId!.Value)).ToList();
        var facts = await factReader.ReadAsync(run.PayRunId, run.CompanyId, run.PeriodStart ?? day, run.PeriodEnd ?? day, employmentIds, cancellationToken).ConfigureAwait(false);
        var found2 = ParallelRules.Compare(legacy, [.. ours.Select(o => new ParallelOurResult(o.Key, o.Value.No, o.Value.Components, o.Value.Net))], codes, facts, tolerance);

        // Acceptances carry over for the same pair of amounts (history is kept: earlier numbers stay).
        // The source is this version's last comparison, or, for a version never worked out, the latest earlier version of the run that was.
        var source = run.CompareNo > 0
            ? (run.Id, run.CompareNo)
            : await db.Set<ParallelRun>().AsNoTracking().Where(r => r.PayRunId == run.PayRunId && r.VersionNo < run.VersionNo && r.CompareNo > 0).OrderByDescending(r => r.VersionNo)
                .Select(r => new ValueTuple<Guid, int>(r.Id, r.CompareNo)).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var earlier = source.Item2 == 0
            ? []
            : await db.Set<ParallelRunDifference>().AsNoTracking().Where(d => d.ParallelRunId == source.Item1 && d.CompareNo == source.Item2 && d.Accepted).ToListAsync(cancellationToken).ConfigureAwait(false);
        string KeyOf(Guid? employment, string? key, Guid? component, string? code, bool net) => $"{employment}|{(employment is null ? key : string.Empty)}|{component}|{(component is null && !net ? code : string.Empty)}|{net}";
        var accepted = earlier.GroupBy(d => KeyOf(d.EmploymentId, d.EmployeeKey, d.ComponentId, d.ComponentCode, d.IsNet)).ToDictionary(g => g.Key, g => g.First());

        var now = clock.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.parallel_runs where id = {run.Id} for update", cancellationToken).ConfigureAwait(false);
            await db.Entry(run).ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (run.Status is not (ParallelStatuses.Imported or ParallelStatuses.Compared))
            {
                return PeopleResult.Conflict(NotComparable, new Dictionary<string, object?> { ["status"] = run.Status });
            }

            var number = run.CompareNo + 1;
            var rows = new List<ParallelRunDifference>(found2.Count);
            foreach (var d in found2)
            {
                var row = new ParallelRunDifference
                {
                    Id = Guid.CreateVersion7(now), CompanyId = run.CompanyId, ParallelRunId = run.Id, CompareNo = number, EmploymentId = d.EmploymentId, EmployeeKey = d.EmployeeKey, ComponentId = d.ComponentId,
                    ComponentCode = d.ComponentCode, IsNet = d.IsNet, LegacyAmount = d.LegacyAmount, OurAmount = d.OurAmount, Difference = d.Difference, CurrencyCode = run.CurrencyCode, Class = d.Class,
                    Hints = JsonSerializer.SerializeToDocument(d.Hints.Select(h => new { code = h.Code, evidence = h.Evidence }), Web),
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                if (ParallelClasses.NeedsAttention(d.Class) && accepted.TryGetValue(KeyOf(d.EmploymentId, d.EmployeeKey, d.ComponentId, d.ComponentCode, d.IsNet), out var before)
                    && before.LegacyAmount == d.LegacyAmount && before.OurAmount == d.OurAmount)
                {
                    row.Accepted = true;
                    row.AcceptedBy = before.AcceptedBy;
                    row.AcceptedAt = before.AcceptedAt;
                    row.AcceptedReason = before.AcceptedReason;
                    row.AssignedTo = before.AssignedTo;
                    row.Comment = before.Comment;
                }

                rows.Add(row);
            }

            // The head of this comparison (live figures are worked out again for the report; the sign-off freezes them).
            var head = ParallelRules.Summarize([.. rows.Select(r => ((Guid?)r.EmploymentId, (string?)r.EmployeeKey, r.Class, r.Accepted, r.IsNet, r.Difference))]);
            run.CompareNo = number;
            run.Status = ParallelStatuses.Compared;
            run.ComparedBy = actor.UserId;
            run.ComparedAt = now;
            run.Summary = SummaryDocument(head, tolerance, number);
            EmploymentApplier.Bump(run, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < rows.Count; i += InsertEvery)
            {
                var batch = rows.GetRange(i, Math.Min(InsertEvery, rows.Count - i));
                db.Set<ParallelRunDifference>().AddRange(batch);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                foreach (var saved in batch)
                {
                    db.Entry(saved).State = EntityState.Detached; // R-2334: a saved row is not looked at again; left tracked, every later batch goes through all the earlier ones
                }
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = run.Id, status = run.Status, compareNo = number, differences = rows.Count, head = HeadView(head) });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }
    }

    private static JsonDocument SummaryDocument(ParallelSummary head, ParallelTolerance tolerance, int compareNo) =>
        JsonSerializer.SerializeToDocument(new
        {
            compareNo, toleranceAmount = tolerance.Amount, tolerancePercent = tolerance.Percent, roundingUnit = tolerance.RoundingUnit, head = HeadView(head),
        }, Web);

    /// <summary>The head as every answer and the kept summary show it; the amounts only for whoever may read every difference in view.</summary>
    internal static object HeadView(ParallelSummary h, bool amounts = true) => new
    {
        employees = h.Employees, matching = h.Matching, withinTolerance = h.WithinTolerance, accepted = h.Accepted, differing = h.Differing, matchingFraction = h.MatchingFraction,
        totalNetDifference = amounts ? h.TotalNetDifference : null, acceptedRows = h.AcceptedRows, acceptedNetDifference = amounts ? h.AcceptedNetDifference : null,
        unexplained = h.Unexplained, byClass = h.ByClass,
    };
}
