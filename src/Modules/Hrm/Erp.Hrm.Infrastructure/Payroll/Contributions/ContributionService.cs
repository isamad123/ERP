using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Contributions;

/// <summary>
/// The contribution shares of a run as the calculation made them (slice S1.37a Build item 6, contract <see cref="IContributionLines"/>): the result lines of the components
/// each employee's frozen contribution data maps to an applicable scheme, with the scheme, share and region read from that frozen data (never worked out again).
/// </summary>
internal sealed class ContributionLines(HrmDbContext db) : IContributionLines
{
    public async Task<IReadOnlyList<ContributionLine>> ForRunAsync(Guid payRunId, string? scheme, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var results = await db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == payRunId).Select(r => new { r.Id, r.EmploymentId }).ToListAsync(ct).ConfigureAwait(false);
        if (results.Count == 0)
        {
            return [];
        }

        var employmentIds = results.Select(r => r.EmploymentId).ToList();
        var snapshots = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == payRunId && employmentIds.Contains(e.EmploymentId))
            .Select(e => new { e.EmploymentId, e.Snapshot }).ToListAsync(ct).ConfigureAwait(false);

        // Per employee: component code (upper case) to the applicable scheme, its share and the region it used.
        var maps = new Dictionary<Guid, Dictionary<string, (string Scheme, string Purpose, string Share, string? Region)>>();
        foreach (var row in snapshots)
        {
            if (Frozen(row.Snapshot) is not { } frozen)
            {
                continue;
            }

            var components = new Dictionary<string, (string, string, string, string?)>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in frozen.Schemes.Where(s => s.Registration == ContributionFrozenScheme.Applicable && s.Scheme is not null && s.Problem is null))
            {
                if (scheme is not null && !string.Equals(s.Code, scheme, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var region = s.Scheme!.Provincial ? frozen.Region : null;
                if (s.Scheme.Employee is { IsPaid: true, Component: { } e })
                {
                    components.TryAdd(e, (s.Code, s.Scheme.Purpose, ContributionCalculation.EmployeeShare, region));
                }

                if (s.Scheme.Employer is { IsPaid: true, Component: { } r })
                {
                    components.TryAdd(r, (s.Code, s.Scheme.Purpose, ContributionCalculation.EmployerShare, region));
                }
            }

            if (components.Count > 0)
            {
                maps[row.EmploymentId] = components;
            }
        }

        if (maps.Count == 0)
        {
            return [];
        }

        var resultIds = results.Where(r => maps.ContainsKey(r.EmploymentId)).Select(r => r.Id).ToList();
        var lines = await (from l in db.Set<PayResultLine>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                           where resultIds.Contains(l.ResultId)
                           select new { l.Id, l.ResultId, l.EmploymentId, l.ComponentId, c.Code, l.Units, l.Rate, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        var answer = new List<ContributionLine>();
        foreach (var l in lines)
        {
            if (maps.TryGetValue(l.EmploymentId, out var map) && map.TryGetValue(l.Code, out var share))
            {
                answer.Add(new ContributionLine(payRunId, l.ResultId, l.Id, l.EmploymentId, share.Scheme, share.Purpose, share.Share, share.Region, l.ComponentId, l.Code, l.Units, l.Rate, l.Amount));
            }
        }

        return [.. answer.OrderBy(x => x.EmploymentId).ThenBy(x => x.Scheme, StringComparer.Ordinal).ThenBy(x => x.Share, StringComparer.Ordinal)];
    }

    /// <summary>The contribution calculator's frozen data in a stored snapshot (null when it froze none: no contribution component in the company then).</summary>
    private static ContributionFrozen? Frozen(JsonDocument stored)
    {
        using var doc = JsonDocument.Parse(PaySnapshotCodec.Unpack(stored));
        return doc.RootElement.TryGetProperty("statutory", out var statutory) && statutory.TryGetProperty(ContributionCalculation.ContributionFlag, out var element)
               && element.ValueKind == JsonValueKind.Object
            ? element.Deserialize<ContributionFrozen>(PaySnapshotCodec.Options)
            : null;
    }
}

/// <summary>The contribution summary and the "who may be missing" list (slice S1.37a Build items 2 and 6; FR-HRM-PAY-20, GHR-06).</summary>
internal sealed class ContributionService(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    EmploymentApplier applier,
    IContributionLines contributions) : IContributionService
{
    public const string RunRequired = ContributionCalculation.RunRequired;
    public const string CompanyRequired = ContributionCalculation.CompanyRequired;
    public const int DefaultPageSize = 100;
    public const int MaxPageSize = 500;

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    /// <summary>
    /// The data scope of the grant on the registrations, applied to the employments the list names (review S1.37a finding 4): the list is about registrations, and
    /// an employee without one has no registration row to locate, so their employment row is located by the registrations' own dimensions (company, employment).
    /// </summary>
    private static readonly ScopeTarget<Employment> RegistrationScope = new(
        "hrm.employment_statutory_registrations",
        new Dictionary<ScopeDimension, System.Linq.Expressions.Expression<Func<Employment, Guid?>>> { [ScopeDimension.Company] = e => e.CompanyId, [ScopeDimension.Employment] = e => e.Id },
        new Dictionary<string, System.Linq.Expressions.Expression<Func<Employment, string?>>>());

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> SummaryAsync(Guid? runId, string? scheme, int? page, int? pageSize, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (runId is not { } id)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["run"] = [RunRequired] });
        }

        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var number = Math.Max(1, page ?? 1);
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, PayRunPermissions.ResultsRead, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The results the caller may read (data scope), then the shares of those results only.
        var visible = (await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var shares = (await contributions.ForRunAsync(id, scheme, ct).ConfigureAwait(false)).Where(s => visible.Contains(s.ResultId)).ToList();
        var lineIds = shares.Select(s => s.ResultLineId).ToList();
        var lineRows = await db.Set<PayResultLine>().AsNoTracking().Where(l => lineIds.Contains(l.Id)).ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultLineAccess.Fields, PayResultLineAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var resolved = await plan.ResolveAsync(lineRows, Source, ct).ConfigureAwait(false);
        var shown = lineRows.Select((l, i) => (l.Id, Access: resolved[i])).ToDictionary(x => x.Id, x => x.Access.Of("amount") >= FieldAccessLevel.ReadOnly && x.Access.Of("units") >= FieldAccessLevel.ReadOnly && x.Access.Of("rate") >= FieldAccessLevel.ReadOnly);
        bool Shown(ContributionLine s) => shown.GetValueOrDefault(s.ResultLineId);

        // Totals per scheme and per region of the lines the caller may see; an employee counts once per scheme.
        var schemes = shares.GroupBy(s => (s.Scheme, s.Purpose)).OrderBy(g => g.Key.Scheme, StringComparer.Ordinal).Select(g => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["scheme"] = g.Key.Scheme,
            ["purpose"] = g.Key.Purpose,
            ["employees"] = g.Select(s => s.EmploymentId).Distinct().Count(),
            ["complete"] = g.All(Shown),
            ["employee"] = Sum(g, ContributionCalculation.EmployeeShare),
            ["employer"] = Sum(g, ContributionCalculation.EmployerShare),
            ["regions"] = g.GroupBy(s => s.Region ?? string.Empty).OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["region"] = r.Key.Length == 0 ? null : r.Key,
                ["employees"] = r.Select(s => s.EmploymentId).Distinct().Count(),
                ["employee"] = Sum(r, ContributionCalculation.EmployeeShare),
                ["employer"] = Sum(r, ContributionCalculation.EmployerShare),
            }).ToList(),
        }).ToList();

        // A page of employees: one row per employee and scheme with both shares.
        var rows = shares.GroupBy(s => (s.EmploymentId, s.Scheme)).ToList();
        var employmentIds = rows.Select(r => r.Key.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        var ordered = rows.OrderBy(r => numbers.GetValueOrDefault(r.Key.EmploymentId), StringComparer.Ordinal).ThenBy(r => r.Key.Scheme, StringComparer.Ordinal).ToList();
        var items = ordered.Skip((number - 1) * size).Take(size).Select(g =>
        {
            var employee = g.FirstOrDefault(s => s.Share == ContributionCalculation.EmployeeShare);
            var employer = g.FirstOrDefault(s => s.Share == ContributionCalculation.EmployerShare);
            var any = g.First();
            var view = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["employmentId"] = g.Key.EmploymentId,
                ["employeeNo"] = numbers.GetValueOrDefault(g.Key.EmploymentId),
                ["scheme"] = g.Key.Scheme,
                ["purpose"] = any.Purpose,
                ["region"] = any.Region,
            };
            if (g.All(Shown))
            {
                view["base"] = (employee ?? employer)?.Base;
                view["employeeRate"] = employee?.Rate;
                view["employerRate"] = employer?.Rate;
                view["employee"] = employee?.Amount;
                view["employer"] = employer?.Amount;
            }

            return view;
        }).ToList();

        // FR-KRN-AUD-02: an answer that shows salary amounts is recorded in the access log before it leaves.
        if (shares.Any(Shown))
        {
            await accessLog.RecordAsync("hrm.pay_results", null, ["lines.amount", "lines.units", "lines.rate"], "view", shares.Where(Shown).Select(s => s.ResultId).Distinct().Count(), ct).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runId"] = run.Id,
            ["runNo"] = run.RunNo,
            ["companyId"] = run.CompanyId,
            ["status"] = run.Status,
            ["currencyCode"] = run.CurrencyCode,
            ["schemes"] = schemes,
            ["total"] = ordered.Count,
            ["page"] = number,
            ["pageSize"] = size,
            ["items"] = items,
        });

        decimal? Sum(IEnumerable<ContributionLine> group, string share)
        {
            var list = group.Where(s => s.Share == share && Shown(s)).ToList();
            return list.Count == 0 ? null : list.Sum(s => s.Amount);
        }
    }

    public async Task<PeopleResult> MissingAsync(Guid? companyId, string? scheme, Guid? employmentId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.RegistrationsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [CompanyRequired] });
        }

        if ((await org.FindAsync(OrgRecordKind.Company, [company], ct).ConfigureAwait(false)).Count == 0)
        {
            return PeopleResult.NotFound;
        }

        var day = asOf ?? await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);

        // The schemes of the company in force on the day.
        var definitions = (await (from p in db.Set<Policy>().AsNoTracking()
                                  join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                                  where p.CompanyId == company && p.PolicyType == ContributionSchemePolicy.PolicyType && v.Status != "draft"
                                        && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day)
                                  select new { p.Code, v.Parameters }).ToListAsync(ct).ConfigureAwait(false))
            .Where(d => scheme is null || string.Equals(d.Code, scheme, StringComparison.OrdinalIgnoreCase))
            .Select(d => (d.Code, Scheme: TryRead(d.Parameters.RootElement), Rule: ContributionSchemePolicy.Eligibility(d.Parameters.RootElement)))
            .Where(d => d.Scheme is not null).OrderBy(d => d.Code, StringComparer.Ordinal).ToList();

        // Current employments of the company under the caller's data scope.
        var employments = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && CurrentStatuses.Contains(e.Status)), RegistrationScope, EmploymentPermissions.RegistrationsRead, Source, ct).ConfigureAwait(false);
        if (employmentId is { } only)
        {
            employments = employments.Where(e => e.Id == only);
        }

        var visible = await employments.Select(e => new { e.Id, e.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false);
        var ids = visible.Select(e => e.Id).ToList();
        var items = new List<Dictionary<string, object?>>();
        if (ids.Count > 0 && definitions.Count > 0)
        {
            // Eligibility rules: the S1.23 evaluator over the attributes of the company's current employments on the day.
            var attributes = definitions.Any(d => d.Rule is not null)
                ? (await PolicyAttributeReader.CompanyAsync(db, company, CurrentStatuses, day, ct).ConfigureAwait(false)).Where(x => ids.Contains(x.Employment.Id)).ToDictionary(x => x.Employment.Id, x => x.Attributes)
                : [];
            var roots = definitions.Where(d => d.Rule is not null).SelectMany(d => PolicyRules.SubtreeRoots(d.Rule!)).Distinct().ToList();
            var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, day, ct).ConfigureAwait(false);

            // Pay structures in force that carry a component a scheme pays into.
            var codes = definitions.SelectMany(d => d.Scheme!.Components()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var components = (await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == company).Select(c => new { c.Id, c.Code }).ToListAsync(ct).ConfigureAwait(false))
                .Where(c => codes.Contains(c.Code, StringComparer.OrdinalIgnoreCase)).ToList();
            var componentIds = components.Select(c => c.Id).ToList();
            var carrying = await (from a in db.Set<CompensationAssignment>().AsNoTracking()
                                  join r in db.Set<SalaryStructureComponent>().AsNoTracking() on a.StructureId equals r.StructureId
                                  where ids.Contains(a.EmploymentId) && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day)
                                        && componentIds.Contains(r.ComponentId) && r.ValidFrom <= day && (r.ValidTo == null || r.ValidTo > day)
                                  select new { a.EmploymentId, r.ComponentId }).ToListAsync(ct).ConfigureAwait(false);
            var codeOf = components.ToDictionary(c => c.Id, c => c.Code);

            var rows = await db.Set<EmploymentStatutoryRegistration>().AsNoTracking()
                .Where(s => ids.Contains(s.EmploymentId) && s.ValidFrom <= day && (s.ValidTo == null || s.ValidTo > day))
                .Select(s => new { s.EmploymentId, s.Scheme, s.IsApplicable }).ToListAsync(ct).ConfigureAwait(false);
            var registered = rows.Select(s => (s.EmploymentId, s.Scheme.ToLowerInvariant())).ToHashSet();
            var applicable = rows.Where(s => s.IsApplicable).Select(s => (s.EmploymentId, s.Scheme.ToLowerInvariant())).ToHashSet();

            foreach (var e in visible.OrderBy(e => e.EmployeeNo, StringComparer.Ordinal))
            {
                foreach (var d in definitions)
                {
                    var reasons = new List<string>();
                    var mine = d.Scheme!.Components().ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (registered.Contains((e.Id, d.Code.ToLowerInvariant())))
                    {
                        // Registered and applicable, but the pay structure in force carries none of the scheme's components: nothing is contributed (review S1.37a finding 1).
                        if (applicable.Contains((e.Id, d.Code.ToLowerInvariant())) && !carrying.Any(c => c.EmploymentId == e.Id && mine.Contains(codeOf[c.ComponentId])))
                        {
                            items.Add(Item(e.Id, e.EmployeeNo, d.Code, ["structure_missing"]));
                        }

                        continue;
                    }

                    if (d.Rule is not null && attributes.TryGetValue(e.Id, out var who) && PolicyRules.Evaluate(d.Rule, who, subtrees).Met)
                    {
                        reasons.Add("eligibility_rule");
                    }

                    if (carrying.Any(c => c.EmploymentId == e.Id && mine.Contains(codeOf[c.ComponentId])))
                    {
                        reasons.Add("pay_structure");
                    }

                    if (reasons.Count > 0)
                    {
                        items.Add(Item(e.Id, e.EmployeeNo, d.Code, reasons));
                    }
                }
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["companyId"] = company,
            ["asOf"] = day,
            ["schemes"] = definitions.Select(d => d.Code).ToList(),
            ["total"] = items.Count,
            ["items"] = items,
        });
    }

    private static Dictionary<string, object?> Item(Guid employmentId, string employeeNo, string scheme, IReadOnlyList<string> reasons) => new(StringComparer.Ordinal)
    {
        ["employmentId"] = employmentId,
        ["employeeNo"] = employeeNo,
        ["scheme"] = scheme,
        ["reasons"] = reasons,
    };

    private static ContributionScheme? TryRead(JsonElement p)
    {
        try
        {
            return ContributionSchemePolicy.Read(p);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
