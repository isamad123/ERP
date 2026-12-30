using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

internal sealed partial class ParallelRunService
{
    public const int MostDifferences = 500;
    private const int AcceptAtMost = 1_000;

    /// <summary>The differences of the current comparison inside the caller's data scope, newest class filter first; amounts and hints only with the salary class (access-logged).</summary>
    public async Task<PeopleResult> DifferencesAsync(Guid id, ParallelDifferenceFilter filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var (run, failure) = await FindAsync(id, ParallelPermissions.Read, "read", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var query = await VisibleAsync(run!, cancellationToken).ConfigureAwait(false);
        if (filter.Class is { Length: > 0 } cls)
        {
            query = query.Where(d => d.Class == cls);
        }

        if (filter.Accepted is { } accepted)
        {
            query = query.Where(d => d.Accepted == accepted);
        }

        if (filter.EmploymentId is { } employment)
        {
            query = query.Where(d => d.EmploymentId == employment);
        }

        if (filter.ComponentId is { } component)
        {
            query = query.Where(d => d.ComponentId == component);
        }

        if (filter.Unexplained == true)
        {
            query = query.Where(d => !d.Accepted && (d.Class == ParallelClasses.AmountDifference || d.Class == ParallelClasses.OnlyLegacy || d.Class == ParallelClasses.OnlyOurs
                || d.Class == ParallelClasses.Unmapped || d.Class == ParallelClasses.UnmatchedEmployee));
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(filter.Limit ?? 100, 1, MostDifferences);
        var skip = Math.Max(0, filter.Offset ?? 0);
        var page = await query.OrderBy(d => d.Class).ThenBy(d => d.EmployeeKey).ThenBy(d => d.ComponentCode).ThenBy(d => d.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = await RowsAsync(run!, page, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = run!.Id, compareNo = run.CompareNo, total, offset = skip, limit = take, items });
    }

    public async Task<PeopleResult> AcceptAsync(Guid id, ParallelAcceptRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var accept = request.Accepted ?? true;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var ids = request.DifferenceIds?.Distinct().ToList() ?? [];
        if (ids.Count == 0 || ids.Count > AcceptAtMost) { errors["differenceIds"] = [PersonService.Required]; }
        var reason = request.Reason?.Trim();
        if (accept && string.IsNullOrEmpty(reason)) { errors["reason"] = [ReasonRequired]; }
        else if (reason is { Length: > 500 }) { errors["reason"] = [PersonService.TooLong]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        // The approval holds the comparison while it counts what is unexplained; an acceptance given or taken back waits for it (review G23 R-3804).
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.parallel_runs where id = {id} for update", cancellationToken).ConfigureAwait(false);
        var status = await db.Set<ParallelRun>().AsNoTracking().Where(r => r.Id == id).Select(r => r.Status).FirstAsync(cancellationToken).ConfigureAwait(false);
        if (status is not (ParallelStatuses.Imported or ParallelStatuses.Compared))
        {
            return PeopleResult.Conflict(NotReviewable, new Dictionary<string, object?> { ["status"] = status });
        }

        var query = (await VisibleAsync(run!, cancellationToken).ConfigureAwait(false)).AsTracking().Where(d => ids.Contains(d.Id));
        var rows = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count != ids.Count)
        {
            return PeopleResult.NotFound; // some are not this comparison's, or outside the caller's scope: never named
        }

        if (accept && rows.Any(r => !ParallelClasses.NeedsAttention(r.Class)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["differenceIds"] = [NotAcceptable] });
        }

        var now = clock.UtcNow;
        foreach (var row in rows)
        {
            row.Accepted = accept;
            row.AcceptedBy = accept ? actor.UserId : null;
            row.AcceptedAt = accept ? now : null;
            row.AcceptedReason = accept ? reason : null;
            EmploymentApplier.Bump(row, now, actor.UserId);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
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

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id, changed = rows.Count, accepted = accept });
    }

    public async Task<PeopleResult> AssignAsync(Guid id, ParallelAssignRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var ids = request.DifferenceIds?.Distinct().ToList() ?? [];
        var comment = request.Comment?.Trim();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (ids.Count == 0 || ids.Count > AcceptAtMost) { errors["differenceIds"] = [PersonService.Required]; }
        if (request.AssignedTo is null && string.IsNullOrEmpty(comment)) { errors["assignedTo"] = [PersonService.Required]; }
        if (comment is { Length: > 1000 }) { errors["comment"] = [PersonService.TooLong]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (run!.Status is not (ParallelStatuses.Imported or ParallelStatuses.Compared))
        {
            return PeopleResult.Conflict(NotReviewable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var rows = await (await VisibleAsync(run, cancellationToken).ConfigureAwait(false)).AsTracking().Where(d => ids.Contains(d.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Count != ids.Count)
        {
            return PeopleResult.NotFound;
        }

        var now = clock.UtcNow;
        foreach (var row in rows)
        {
            if (request.AssignedTo is { } to) { row.AssignedTo = to; }
            if (!string.IsNullOrEmpty(comment)) { row.Comment = comment; }
            EmploymentApplier.Bump(row, now, actor.UserId);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = run.Id, changed = rows.Count });
    }

    /// <summary>The current comparison's differences the caller may see (company, then the data scope on the employment).</summary>
    private async Task<IQueryable<ParallelRunDifference>> VisibleAsync(ParallelRun run, CancellationToken cancellationToken)
    {
        var query = db.Set<ParallelRunDifference>().AsNoTracking().Where(d => d.ParallelRunId == run.Id && d.CompareNo == run.CompareNo);
        return await scope.ApplyAsync(query, ParallelRunDifferenceAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rows as the answer shows them: amounts and hints only where the caller's field access allows (per row, by the scope of the roles that cover it); access-logged.</summary>
    private async Task<List<Dictionary<string, object?>>> RowsAsync(ParallelRun run, List<ParallelRunDifference> page, CancellationToken cancellationToken)
    {
        var plan = await fields.PlanAsync(ParallelRunDifferenceAccess.Fields, ParallelRunDifferenceAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(page, Source, cancellationToken).ConfigureAwait(false);
        var employmentIds = page.Where(d => d.EmploymentId is not null).Select(d => d.EmploymentId!.Value).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var items = new List<Dictionary<string, object?>>(page.Count);
        var amountsShown = 0;
        for (var i = 0; i < page.Count; i++)
        {
            var d = page[i];
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = d.Id, ["employmentId"] = d.EmploymentId, ["employeeNo"] = d.EmploymentId is { } e && numbers.TryGetValue(e, out var no) ? no : null, ["employeeKey"] = d.EmployeeKey,
                ["componentId"] = d.ComponentId, ["componentCode"] = d.ComponentCode, ["isNet"] = d.IsNet, ["class"] = d.Class, ["accepted"] = d.Accepted, ["acceptedReason"] = d.AcceptedReason,
                ["acceptedBy"] = d.AcceptedBy, ["acceptedAt"] = d.AcceptedAt, ["assignedTo"] = d.AssignedTo, ["comment"] = d.Comment, ["currencyCode"] = d.CurrencyCode, ["rowVersion"] = d.RowVersion,
            };
            var a = access[i];
            var shown = false;
            if (a.Of("legacy_amount") >= FieldAccessLevel.ReadOnly) { row["legacyAmount"] = d.LegacyAmount; shown = true; }
            if (a.Of("our_amount") >= FieldAccessLevel.ReadOnly) { row["ourAmount"] = d.OurAmount; shown = true; }
            if (a.Of("difference") >= FieldAccessLevel.ReadOnly) { row["difference"] = d.Difference; shown = true; }
            if (a.Of("hints") >= FieldAccessLevel.ReadOnly) { row["hints"] = d.Hints.RootElement.Clone(); }
            if (shown)
            {
                amountsShown++;
            }

            items.Add(row);
        }

        if (amountsShown > 0)
        {
            await accessLog.RecordAsync("hrm.parallel_run_differences", run.Id, ["legacy_amount", "our_amount", "difference"], "view", amountsShown, cancellationToken).ConfigureAwait(false);
        }

        return items;
    }

    public async Task<IReadOnlyList<JsonObject>?> ExportRowsAsync(Guid id, CancellationToken cancellationToken)
    {
        var (run, failure) = await FindAsync(id, ParallelPermissions.Read, "read", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return null;
        }

        var list = await (await VisibleAsync(run!, cancellationToken).ConfigureAwait(false)).OrderBy(d => d.Class).ThenBy(d => d.EmployeeKey).ThenBy(d => d.ComponentCode).ThenBy(d => d.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = await RowsAsync(run!, list, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new JsonObject
        {
            ["employeeNo"] = r["employeeNo"] as string, ["employeeKey"] = r["employeeKey"] as string, ["componentCode"] = r["componentCode"] as string, ["isNet"] = (bool)r["isNet"]!, ["class"] = (string)r["class"]!,
            ["legacyAmount"] = r.TryGetValue("legacyAmount", out var l) && l is decimal ld ? ld.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : null,
            ["ourAmount"] = r.TryGetValue("ourAmount", out var o) && o is decimal od ? od.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : null,
            ["difference"] = r.TryGetValue("difference", out var f) && f is decimal fd ? fd.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) : null,
            ["accepted"] = (bool)r["accepted"]!, ["acceptedReason"] = r["acceptedReason"] as string,
        })];
    }
}
