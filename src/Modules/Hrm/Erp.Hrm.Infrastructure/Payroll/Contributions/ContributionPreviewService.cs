using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Contributions;

/// <summary>
/// The impact preview of new contribution versions (slice S1.37 Build item 10; GHR-08, FR-HRM-PAY-21): <c>POST /api/hrm/pay/contributions/preview</c> {runId, versionIds,
/// employmentIds?}. The same mechanism as the S1.36b tax preview: each chosen employee's stored snapshot of a calculated or later run is calculated twice by the same pure engine,
/// as stored and with the named versions put in place of what was frozen: a <c>contribution_scheme</c> policy version of the run's company replaces the scheme of its code (for
/// employees whose registration made it applicable, its tables are read as the calculator would on the employee's frozen day unless a named table version replaces them), and a
/// statutory table version replaces the table of its code in every applicable scheme. Old and new amounts per contribution component and employee, and the totals, are answered;
/// nothing is written. Permission <c>hrm.pay.results.read</c> and <c>hrm.policies.read</c>, the run in the caller's scope, only results the caller may read with the salary class
/// (GHR-06; the answer is recorded in the access log). A scheme that was not in force for an employee (a new code) cannot be previewed on that employee's snapshot: their
/// registration was never frozen (R-426).
/// </summary>
internal sealed class ContributionPreviewService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IEnumerable<IStatutoryCalculator> calculators) : IContributionPreviewService
{
    public const string RunNotCalculated = ContributionPreviewKeys.RunNotCalculated;
    public const string VersionUnknown = ContributionPreviewKeys.VersionUnknown;
    public const string TooMany = ContributionPreviewKeys.TooMany;

    /// <summary>The most employees one preview recalculates.</summary>
    public const int MostEmployees = 500;

    private static readonly string[] Calculated = ["calculated", "validated", "in_review", "approved", "locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PreviewAsync(ContributionPreviewInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, ct).ConfigureAwait(false) || !await permissions.HasPermissionAsync(PolicyPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.RunId is null)
        {
            errors["runId"] = [ContributionCalculation.RunRequired];
        }

        if (input.VersionIds is not { Count: > 0 })
        {
            errors["versionIds"] = [VersionUnknown];
        }

        if ((input.EmploymentIds?.Count ?? 0) > MostEmployees)
        {
            errors["employmentIds"] = [TooMany];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == input.RunId, ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayRunPermissions.ResultsRead, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (run.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary)
        {
            return PeopleResult.Conflict(EarlySalary.EarlySalaryRuns.Provisional); // S1.82a (R-2108): its figures are provisional
        }

        if (!Calculated.Contains(run.Status))
        {
            return PeopleResult.Conflict(RunNotCalculated);
        }

        // The versions: contribution_scheme policy versions of the run's company, statutory table versions of the company or tenant-wide.
        var ids = input.VersionIds!.Distinct().ToList();
        var schemes = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                             join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                             where ids.Contains(v.Id) && p.CompanyId == run.CompanyId && p.PolicyType == ContributionSchemePolicy.PolicyType
                             select new { v.Id, p.Code, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        var heads = await db.Set<StatutoryTable>().AsNoTracking().Where(t => ids.Contains(t.Id) && (t.CompanyId == null || t.CompanyId == run.CompanyId)).ToListAsync(ct).ConfigureAwait(false);
        if (ids.Any(id => schemes.All(s => s.Id != id) && heads.All(t => t.Id != id))
            || schemes.GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1) || heads.GroupBy(t => t.Code).Any(g => g.Count() > 1))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["versionIds"] = [VersionUnknown] });
        }

        var named = new Dictionary<string, (Guid Version, ContributionScheme Scheme)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in schemes)
        {
            try
            {
                named[s.Code] = (s.Id, ContributionSchemePolicy.Read(s.Parameters.RootElement));
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["versionIds"] = [ContributionCalculation.SchemeInvalid] });
            }
        }

        var tables = new Dictionary<string, FrozenStatutoryTable>(StringComparer.Ordinal);
        foreach (var head in heads)
        {
            tables[head.Code] = await StatutoryTableReader.VersionAsync(db, head, ct).ConfigureAwait(false);
        }

        // Only employees whose result the caller may read, with the salary class of that result (as the run's results list).
        var visible = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var resolved = await plan.ResolveAsync(visible, Source, ct).ConfigureAwait(false);
        var allowed = visible.Where((r, i) => resolved[i].Of("employer_cost") >= FieldAccessLevel.ReadOnly).Select(r => r.EmploymentId).Distinct().ToList();
        var employees = db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status == "calculated" && allowed.Contains(e.EmploymentId)); // as the tax preview: only rows with a calculated result
        if (input.EmploymentIds is { Count: > 0 } chosen)
        {
            employees = employees.Where(e => chosen.Contains(e.EmploymentId));
        }

        var rows = await (from e in employees
                          join emp in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals emp.Id
                          orderby emp.EmployeeNo, e.EmploymentId
                          select new { e.EmploymentId, emp.EmployeeNo, e.Snapshot }).Take(MostEmployees + 1).ToListAsync(ct).ConfigureAwait(false);
        var truncated = rows.Count > MostEmployees;
        var registered = calculators.ToList();
        var cache = new Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?>();
        var answers = new List<Dictionary<string, object?>>();
        var totals = new SortedDictionary<string, (decimal Old, decimal New)>(StringComparer.Ordinal);
        foreach (var row in rows.Take(MostEmployees))
        {
            var snapshot = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(row.Snapshot));
            var codes = snapshot.Components.Where(c => c.Versions.Any(v => v.Flags.TryGetValue(ContributionCalculation.ContributionFlag, out var on) && on)).Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var before = PayEngine.Calculate(snapshot, registered);
            var changed = await SubstituteAsync(db, snapshot, named, tables, run.CompanyId, run.CurrencyCode, cache, ct).ConfigureAwait(false);
            var after = changed is null ? before : PayEngine.Calculate(changed, registered);
            var lines = codes.Order(StringComparer.Ordinal).Select(code =>
            {
                var o = before.Complete ? before.Lines.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase))?.Amount : null;
                var n = after.Complete ? after.Lines.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase))?.Amount : null;
                if (o is { } a && n is { } b)
                {
                    var t = totals.GetValueOrDefault(code);
                    totals[code] = (t.Old + a, t.New + b);
                }

                return new Dictionary<string, object?>(StringComparer.Ordinal) { ["component"] = code, ["old"] = o, ["new"] = n, ["difference"] = o is { } x && n is { } y ? y - x : null };
            }).ToList();
            answers.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["employmentId"] = row.EmploymentId,
                ["employeeNo"] = row.EmployeeNo,
                ["changed"] = changed is not null,
                ["lines"] = lines,
                ["oldProblem"] = before.Complete || before.Problems.Count == 0 ? null : before.Problems[0].Key,
                ["newProblem"] = after.Complete || after.Problems.Count == 0 ? null : after.Problems[0].Key,
            });
        }

        await accessLog.RecordAsync("hrm.pay_results", null, ["contributions"], "view", answers.Count, ct).ConfigureAwait(false); // salary figures of each employee (FR-KRN-AUD-02)
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runId"] = run.Id,
            ["runNo"] = run.RunNo,
            ["currencyCode"] = run.CurrencyCode,
            ["versions"] = schemes.Select(s => new Dictionary<string, object?> { ["id"] = s.Id, ["kind"] = ContributionSchemePolicy.PolicyType, ["code"] = s.Code })
                .Concat(heads.Select(t => new Dictionary<string, object?> { ["id"] = t.Id, ["kind"] = "table", ["code"] = t.Code, ["validFrom"] = t.ValidFrom })).ToList(),
            ["employees"] = answers,
            ["truncated"] = truncated,
            ["totals"] = totals.Select(t => new Dictionary<string, object?> { ["component"] = t.Key, ["old"] = t.Value.Old, ["new"] = t.Value.New, ["difference"] = t.Value.New - t.Value.Old }).ToList(),
        });
    }

    /// <summary>
    /// The snapshot with the named versions in place of the frozen contribution data, or null when nothing of it changes (no contribution data, or none of the named codes
    /// was frozen for the employee). Only schemes whose registration was applicable read tables, as the calculator.
    /// </summary>
    internal static async Task<PaySnapshot?> SubstituteAsync(
        HrmDbContext db, PaySnapshot snapshot, Dictionary<string, (Guid Version, ContributionScheme Scheme)> named, Dictionary<string, FrozenStatutoryTable> tables, Guid company, string currency,
        Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?> cache, CancellationToken ct)
    {
        if (!snapshot.Statutory.TryGetValue(ContributionCalculation.ContributionFlag, out var element) || element.ValueKind != JsonValueKind.Object
            || element.Deserialize<ContributionFrozen>(PaySnapshotCodec.Options) is not { } frozen)
        {
            return null;
        }

        var changed = false;
        var schemes = new List<ContributionFrozenScheme>();
        foreach (var s in frozen.Schemes)
        {
            var replaced = named.TryGetValue(s.Code, out var n);
            var scheme = replaced ? n.Scheme : s.Scheme;
            var touchesTable = scheme is not null && scheme.TableCodes().Any(tables.ContainsKey);
            if ((!replaced && !touchesTable) || s.Registration != ContributionFrozenScheme.Applicable)
            {
                schemes.Add(replaced ? s with { PolicyVersionId = n.Version, Scheme = n.Scheme } : s);
                changed |= replaced;
                continue;
            }

            var list = new List<SnapshotTable>();
            string? problem = null;
            string? detail = null;
            foreach (var code in scheme!.TableCodes())
            {
                FrozenStatutoryTable? table;
                if (tables.TryGetValue(code, out var given))
                {
                    table = given;
                }
                else if (s.Tables.FirstOrDefault(t => t.Code == code) is { } kept)
                {
                    list.Add(kept);
                    continue;
                }
                else if (!cache.TryGetValue((code, frozen.AsOf), out table))
                {
                    table = await StatutoryTableReader.InForceAsync(db, company, code, frozen.AsOf, ct).ConfigureAwait(false);
                    cache[(code, frozen.AsOf)] = table;
                }

                if (table is null)
                {
                    continue; // the calculation names the missing table
                }

                if (table.Currency is { } c && c != currency)
                {
                    (problem, detail) = (ContributionCalculation.TableCurrency, $"{code}: {c}, pay group {currency}");
                    break;
                }

                list.Add(table.Table);
            }

            schemes.Add(s with { PolicyVersionId = replaced ? n.Version : s.PolicyVersionId, Scheme = scheme, Tables = problem is null ? list : [], Problem = problem, ProblemDetail = detail });
            changed = true;
        }

        if (!changed)
        {
            return null;
        }

        var statutory = new Dictionary<string, JsonElement>(snapshot.Statutory, StringComparer.Ordinal)
        {
            [ContributionCalculation.ContributionFlag] = JsonSerializer.SerializeToElement(frozen with { Schemes = schemes }, PaySnapshotCodec.Options),
        };
        return snapshot with { Statutory = statutory };
    }
}
