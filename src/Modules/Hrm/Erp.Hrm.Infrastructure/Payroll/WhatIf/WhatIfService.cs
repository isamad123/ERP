using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Contributions;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.Payroll.Tax;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.WhatIf;

/// <summary>
/// The what-if simulation (slice S1.75a item 1; FR-HRM-PAY-36; ruling R-1330): <c>POST /api/hrm/pay/whatif</c> {runId | payPeriodId, changes, employmentIds?}. Each person's stored
/// snapshot of the run is calculated by today's engine as it was frozen and again with the change set put in place (<see cref="WhatIfRules"/>; the compensation facts as the S1.39a
/// retroactive reader reads them, the tax and contribution versions through the same substitution as the S1.36b and S1.37b previews), in batches so a run of 10,000 is never held
/// whole. Nothing is written but the access log; a locked run's rows are never touched (FR-XM-05), a simulation never feeds a pay run, and nothing is stored but the optional export.
/// Permission <c>hrm.pay.simulate</c>, the run and its results in the caller's scope, only people whose results the caller may read with the salary class (access-logged,
/// FR-KRN-AUD-02); a change that names a policy or table version also needs <c>hrm.policies.read</c>.
/// </summary>
internal sealed class WhatIfService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IEnumerable<IStatutoryCalculator> calculators) : IWhatIfService
{
    private static readonly string[] Calculated = ["calculated", "validated", "in_review", "approved", "locked", "paid", "posted", "closed"];
    private const int Batch = 250;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> SimulateAsync(WhatIfInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var plan = await PrepareAsync(input, ct).ConfigureAwait(false);
        if (plan.Failure is { } failure)
        {
            return failure;
        }

        var run = plan.Run!;
        var all = new WhatIfRules.Accumulator(WhatIfRules.MostListed);
        var engineNotes = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            var page = await ReadAsync(plan, cursor, Batch, all.Add, engineNotes, ct).ConfigureAwait(false);
            if (page is null)
            {
                break;
            }

            cursor = page;
        }

        var summary = all.Summary();
        var people = all.People();
        await accessLog.RecordAsync("hrm.pay_results", run.Id, ["whatif"], "view", summary.Employees, ct).ConfigureAwait(false); // salary figures of each person (FR-KRN-AUD-02)
        var numbers = plan.EmployeeNos;
        return new PeopleResult(PeopleOutcome.Done, Body: new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runId"] = run.Id,
            ["runNo"] = run.RunNo,
            ["kind"] = run.Kind,
            ["currencyCode"] = run.CurrencyCode,
            ["periodStart"] = Iso(plan.PeriodStart),
            ["periodEnd"] = Iso(plan.PeriodEnd),
            ["engineVersion"] = PayEngine.Version,
            ["explanation"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["changes"] = plan.Descriptions,
                ["notes"] = Notes(engineNotes),
            },
            ["summary"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["employees"] = summary.Employees,
                ["changed"] = summary.Changed,
                ["incomplete"] = summary.Incomplete,
                ["hypothetical"] = summary.Hypothetical,
                ["removed"] = summary.Removed,
                ["before"] = Totals(summary.Before),
                ["after"] = Totals(summary.After),
                ["difference"] = Totals(summary.After, summary.Before),
            },
            ["components"] = summary.Components.Where(c => c.Difference != 0m || c.Before != 0m || c.After != 0m).Select(c => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["componentId"] = c.ComponentId,
                ["code"] = c.Code,
                ["kind"] = c.Kind,
                ["statutory"] = c.Statutory,
                ["before"] = M(c.Before),
                ["after"] = M(c.After),
                ["difference"] = M(c.Difference),
            }).ToList(),
            ["people"] = people.Select(p => Person(p, numbers)).ToList(),
            ["truncated"] = all.Candidates > people.Count,
        });
    }

    public async Task<WhatIfExportPage?> ExportPageAsync(WhatIfInput input, string? after, int people, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var plan = await PrepareAsync(input, ct).ConfigureAwait(false);
        if (plan.Failure is not null)
        {
            return null;
        }

        var rows = new List<JsonObject>();
        var persons = new List<(WhatIfPerson Person, string No)>();
        var next = await ReadAsync(plan, after, Math.Clamp(people, 1, 1000), (p, no) => persons.Add((p, no)), new HashSet<string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
        foreach (var (p, no) in persons.OrderBy(x => x.No, StringComparer.Ordinal).ThenBy(x => x.Person.EmploymentId))
        {
            if (!p.Changed && p.Comparable)
            {
                continue;
            }

            foreach (var l in p.Lines.Where(l => l.Difference != 0m))
            {
                rows.Add(ExportRow(no, p, l.Code, l.Before, l.After, null));
            }

            if (p.Comparable)
            {
                rows.Add(ExportRow(no, p, "net", p.Before.Net, p.After.Net, null));
            }
            else
            {
                rows.Add(ExportRow(no, p, "net", null, null, p.Problems.Count > 0 ? p.Problems[0].Key : WhatIfRules.Unchanged));
            }
        }

        await accessLog.RecordAsync("hrm.pay_results", plan.Run!.Id, ["whatif"], "export", persons.Count, ct).ConfigureAwait(false);
        return new WhatIfExportPage(rows, next);
    }

    private static JsonObject ExportRow(string no, WhatIfPerson p, string code, decimal? before, decimal? after, string? problem) => new()
    {
        ["employeeNo"] = no,
        ["componentCode"] = code,
        ["before"] = before is { } b ? M(b) : null,
        ["after"] = after is { } a ? M(a) : null,
        ["difference"] = before is { } x && after is { } y ? M(y - x) : null,
        ["hypothetical"] = p.Hypothetical,
        ["removed"] = p.Removed,
        ["problem"] = problem,
    };

    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
    // The plan: everything a simulation needs that is read once (the run, who may be shown, the change set turned into steps).
    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    private sealed record Step(IReadOnlySet<Guid>? Applies, Func<PaySnapshot, CancellationToken, Task<PaySnapshot?>> Apply);

    private sealed record Addition(Guid Template, int Count);

    private sealed class Plan
    {
        public PeopleResult? Failure { get; init; }

        public PayRun? Run { get; init; }

        public DateOnly PeriodStart { get; init; }

        public DateOnly PeriodEnd { get; init; }

        public List<Guid> Allowed { get; init; } = [];

        public Dictionary<Guid, string> EmployeeNos { get; } = [];

        public List<Step> Steps { get; } = [];

        public HashSet<Guid> Removed { get; } = [];

        public List<Addition> Additions { get; } = [];

        public List<IReadOnlyDictionary<string, object?>> Descriptions { get; } = [];

        public IReadOnlyList<IStatutoryCalculator> Calculators { get; init; } = [];
    }

    private static Plan Fail(PeopleResult failure) => new() { Failure = failure };

    private async Task<Plan> PrepareAsync(WhatIfInput input, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(WhatIfPermissions.Simulate, ct).ConfigureAwait(false))
        {
            return Fail(PeopleResult.Forbidden());
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.RunId is null && input.PayPeriodId is null)
        {
            errors["runId"] = [WhatIfRules.RunOrPeriodRequired];
        }

        foreach (var (k, v) in WhatIfRules.Validate(input.Changes))
        {
            errors[k] = v;
        }

        if (errors.Count > 0)
        {
            return Fail(PeopleResult.Fields(errors));
        }

        var runQuery = db.Set<PayRun>().AsNoTracking();
        var run = input.RunId is { } id
            ? await runQuery.FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false)
            : await runQuery.Where(r => r.PayPeriodId == input.PayPeriodId && r.Kind == "regular" && r.Status != "cancelled").OrderBy(r => r.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (run is null || !await scope.AllowsActionAsync(run, PayRunAccess.Scope, WhatIfPermissions.Simulate, Source, ct).ConfigureAwait(false))
        {
            return Fail(PeopleResult.NotFound);
        }

        if (run.Kind == Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary)
        {
            return Fail(PeopleResult.Conflict(EarlySalary.EarlySalaryRuns.Provisional)); // S1.82a (R-2108): its figures are provisional
        }

        if (!Calculated.Contains(run.Status))
        {
            return Fail(PeopleResult.Conflict(WhatIfRules.RunNotCalculated));
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == run.PayPeriodId, ct).ConfigureAwait(false);

        // The people the caller may see with the salary class (as the run's results list; the same answer as the S1.36b and S1.37b previews).
        var visible = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
        var fieldPlan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var resolved = await fieldPlan.ResolveAsync(visible, Source, ct).ConfigureAwait(false);
        var allowed = visible.Where((r, i) => resolved[i].Of("net") >= FieldAccessLevel.ReadOnly).Select(r => r.EmploymentId).Distinct().ToList();
        if (visible.Count > 0 && allowed.Count == 0)
        {
            return Fail(PeopleResult.Forbidden(WhatIfRules.SalaryClass)); // results the caller may see but not read the salary class of: never figures (a run with no results shows nobody)
        }

        if (input.EmploymentIds is { Count: > 0 } named)
        {
            allowed = [.. allowed.Intersect(named)];
        }

        var inRun = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status == "calculated" && allowed.Contains(e.EmploymentId))
            .Select(e => e.EmploymentId).ToListAsync(ct).ConfigureAwait(false);
        if (inRun.Count > WhatIfRules.MostPeople)
        {
            return Fail(PeopleResult.Conflict(WhatIfRules.TooManyPeople));
        }

        var plan = new Plan
        {
            Run = run,
            PeriodStart = period.StartDate,
            PeriodEnd = period.EndDate,
            Allowed = inRun,
            Calculators = [.. calculators.OrderBy(c => c.Code, StringComparer.Ordinal)],
        };

        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => inRun.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo }).ToListAsync(ct).ConfigureAwait(false);
        foreach (var n in numbers)
        {
            plan.EmployeeNos[n.Id] = n.EmployeeNo;
        }

        var shown = inRun.ToHashSet();
        var changes = input.Changes!;
        var structureCache = new Dictionary<Guid, (List<SnapshotStructureRow> Rows, List<SnapshotComponent> Components)>();
        for (var index = 0; index < changes.Count; index++)
        {
            var change = changes[index];
            var at = $"changes[{index.ToString(CultureInfo.InvariantCulture)}]";
            var applies = change.EmploymentIds is { Count: > 0 } ids ? ids.Where(shown.Contains).ToHashSet() : null;
            var description = new Dictionary<string, object?>(StringComparer.Ordinal) { ["index"] = index, ["kind"] = change.Kind };
            string? failure = null;
            string? field = null;
            switch (change.Kind)
            {
                case WhatIfKinds.Raise:
                    {
                        var from = change.From ?? period.StartDate;
                        if (from > period.EndDate)
                        {
                            (field, failure) = (".from", WhatIfRules.FromInvalid);
                            break;
                        }

                        var components = change.ComponentIds is { Count: > 0 } c ? c.ToHashSet() : null;
                        var percent = change.Percent!.Value;
                        description["percent"] = percent.ToString("0.####", CultureInfo.InvariantCulture);
                        description["from"] = Iso(from);
                        description["components"] = components is null ? (object?)null : await CodesAsync(components, ct).ConfigureAwait(false);
                        plan.Steps.Add(new Step(applies, (s, _) => Task.FromResult(WhatIfRules.Raise(s, from, percent, components))));
                        break;
                    }

                case WhatIfKinds.Compensation:
                    {
                        var from = change.From ?? period.StartDate;
                        if (from > period.EndDate)
                        {
                            (field, failure) = (".from", WhatIfRules.FromInvalid);
                            break;
                        }

                        if (change.StructureId is { } sid && !await db.Set<SalaryStructure>().AsNoTracking().AnyAsync(x => x.Id == sid && x.CompanyId == run.CompanyId, ct).ConfigureAwait(false))
                        {
                            (field, failure) = (".structureId", WhatIfRules.StructureUnknown);
                            break;
                        }

                        var lines = change.Lines!;
                        var wanted = lines.Select(l => l.ComponentId!.Value).Distinct().ToList();
                        var known = await db.Set<PayComponent>().AsNoTracking().Where(x => x.CompanyId == run.CompanyId && wanted.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
                        if (wanted.Any(w => !known.Contains(w)))
                        {
                            (field, failure) = (".lines", WhatIfRules.ComponentRequired);
                            break;
                        }

                        description["from"] = Iso(from);
                        description["structureId"] = change.StructureId;
                        description["lines"] = lines.Count;
                        var structure = change.StructureId;
                        plan.Steps.Add(new Step(applies, async (s, token) =>
                        {
                            var row = s.Compensation.Where(x => x.ValidFrom <= from && (x.ValidTo is null || x.ValidTo > from)).OrderByDescending(x => x.ValidFrom).FirstOrDefault();
                            var structureId = structure ?? row?.StructureId;
                            if (structureId is null)
                            {
                                return null;
                            }

                            if (!structureCache.TryGetValue(structureId.Value, out var facts))
                            {
                                facts = await PaySnapshotBuilder.StructureFactsAsync(db, run.CompanyId, structureId.Value, from, period.EndDate, token).ConfigureAwait(false);
                                structureCache[structureId.Value] = facts;
                            }

                            var rows = WhatIfRules.ProposedCompensation(s.Compensation, from, structureId.Value, row?.CurrencyCode ?? s.Run.CurrencyCode, lines);
                            var (changed, _) = RetroRules.WhatIf(s, new RetroFacts(rows, facts.Rows, facts.Components, null, null, []));
                            return changed;
                        }));
                        break;
                    }

                case WhatIfKinds.ComponentVersion:
                    {
                        var version = await (from v in db.Set<PayComponentVersion>().AsNoTracking()
                                             join c in db.Set<PayComponent>().AsNoTracking() on v.ComponentId equals c.Id
                                             where v.Id == change.VersionId && c.CompanyId == run.CompanyId
                                             select new { Version = v, c.Code }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                        if (version is null)
                        {
                            (field, failure) = (".versionId", WhatIfRules.VersionUnknown);
                            break;
                        }

                        var frozen = PaySnapshotBuilder.Version(version.Version);
                        var componentId = version.Version.ComponentId;
                        description["versionId"] = version.Version.Id;
                        description["component"] = version.Code;
                        description["from"] = Iso(version.Version.ValidFrom);
                        plan.Steps.Add(new Step(applies, (s, _) => Task.FromResult(WhatIfRules.ComponentVersion(s, componentId, frozen))));
                        break;
                    }

                case WhatIfKinds.PolicyVersion:
                    {
                        if (!await permissions.HasPermissionAsync(PolicyPermissions.Read, ct).ConfigureAwait(false))
                        {
                            return Fail(PeopleResult.Forbidden());
                        }

                        var step = await PolicyStepAsync(change.VersionId!.Value, run, applies, description, ct).ConfigureAwait(false);
                        if (step.Error is { } error)
                        {
                            (field, failure) = (".versionId", error);
                            break;
                        }

                        plan.Steps.AddRange(step.Steps);
                        break;
                    }

                case WhatIfKinds.Headcount:
                    {
                        var remove = (change.Remove ?? []).Distinct().ToList();
                        if (remove.Any(x => !shown.Contains(x)))
                        {
                            (field, failure) = (".remove", WhatIfRules.RemoveUnknown);
                            break;
                        }

                        if ((change.Count ?? 0) > 0 && (change.TemplateEmploymentId is not { } t || !shown.Contains(t)))
                        {
                            (field, failure) = (".templateEmploymentId", WhatIfRules.TemplateUnknown);
                            break;
                        }

                        plan.Removed.UnionWith(remove);
                        description["remove"] = remove.Count;
                        description["add"] = change.Count ?? 0;
                        if ((change.Count ?? 0) > 0)
                        {
                            plan.Additions.Add(new Addition(change.TemplateEmploymentId!.Value, change.Count!.Value));
                            description["template"] = plan.EmployeeNos.GetValueOrDefault(change.TemplateEmploymentId.Value);
                        }

                        break;
                    }
            }

            if (failure is not null)
            {
                return Fail(PeopleResult.Fields(new Dictionary<string, string[]> { [at + field] = [failure] }));
            }

            plan.Descriptions.Add(description);
        }

        if (plan.Additions.Sum(a => a.Count) > WhatIfRules.MostAdded)
        {
            return Fail(PeopleResult.Fields(new Dictionary<string, string[]> { ["changes"] = [WhatIfRules.CountInvalid] }));
        }

        return plan;
    }

    private async Task<List<string>> CodesAsync(IEnumerable<Guid> components, CancellationToken ct)
    {
        var ids = components.ToList();
        return await db.Set<PayComponent>().AsNoTracking().Where(c => ids.Contains(c.Id)).OrderBy(c => c.Code).Select(c => c.Code).ToListAsync(ct).ConfigureAwait(false);
    }

    private sealed record PolicySteps(IReadOnlyList<Step> Steps, string? Error);

    /// <summary>A tax rule, contribution scheme or statutory table version of the run's company (or tenant-wide for a table) as the steps that put it in place of what the snapshots froze.</summary>
    private async Task<PolicySteps> PolicyStepAsync(Guid versionId, PayRun run, IReadOnlySet<Guid>? applies, Dictionary<string, object?> description, CancellationToken ct)
    {
        var policy = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                            join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                            where v.Id == versionId && p.CompanyId == run.CompanyId
                            select new { v.Id, p.Code, p.PolicyType, v.Parameters }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var cache = new Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?>();
        if (policy is not null)
        {
            description["versionId"] = policy.Id;
            description["policyType"] = policy.PolicyType;
            description["code"] = policy.Code;
            try
            {
                if (policy.PolicyType == TaxRulePolicy.PolicyType)
                {
                    var rule = TaxRulePolicy.Read(policy.Parameters.RootElement);
                    var companyOwned = new Dictionary<Guid, bool>();
                    return new PolicySteps([new Step(applies, (s, token) =>
                        TaxPreviewService.SubstituteAsync(db, s, (policy.Id, policy.Code, rule), [], [], run.CompanyId, cache, companyOwned, token))], null);
                }

                if (policy.PolicyType == ContributionSchemePolicy.PolicyType)
                {
                    var named = new Dictionary<string, (Guid Version, ContributionScheme Scheme)>(StringComparer.OrdinalIgnoreCase)
                    {
                        [policy.Code] = (policy.Id, ContributionSchemePolicy.Read(policy.Parameters.RootElement)),
                    };
                    return new PolicySteps([new Step(applies, (s, token) =>
                        ContributionPreviewService.SubstituteAsync(db, s, named, new Dictionary<string, FrozenStatutoryTable>(StringComparer.Ordinal), run.CompanyId, run.CurrencyCode, cache, token))], null);
                }
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return new PolicySteps([], WhatIfRules.VersionUnknown);
            }

            return new PolicySteps([], WhatIfRules.PolicyTypeUnsupported);
        }

        var head = await db.Set<StatutoryTable>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == versionId && (t.CompanyId == null || t.CompanyId == run.CompanyId), ct).ConfigureAwait(false);
        if (head is null)
        {
            return new PolicySteps([], WhatIfRules.VersionUnknown);
        }

        description["versionId"] = head.Id;
        description["policyType"] = "statutory_table";
        description["code"] = head.Code;
        var taxTable = (await TaxCalculator.VersionAsync(db, head, ct).ConfigureAwait(false)).Table;
        var contributionTable = await StatutoryTableReader.VersionAsync(db, head, ct).ConfigureAwait(false);
        var tenantWide = head.CompanyId is null ? new HashSet<Guid> { head.Id } : [];
        var taxOwned = new Dictionary<Guid, bool>();
        var contributionNamed = new Dictionary<string, (Guid Version, ContributionScheme Scheme)>(StringComparer.OrdinalIgnoreCase);
        var tables = new Dictionary<string, FrozenStatutoryTable>(StringComparer.Ordinal) { [head.Code] = contributionTable };
        return new PolicySteps(
        [
            new Step(applies, (s, token) => TaxPreviewService.SubstituteAsync(db, s, null, [taxTable], tenantWide, run.CompanyId, cache, taxOwned, token)),
            new Step(applies, (s, token) => ContributionPreviewService.SubstituteAsync(db, s, contributionNamed, tables, run.CompanyId, run.CurrencyCode, cache, token)),
        ], null);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
    // The calculation: a page of people (by employee number) worked out twice, each handed to the visitor. Returns the cursor of the next page, or null at the end.
    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    private async Task<string?> ReadAsync(Plan plan, string? after, int take, Action<WhatIfPerson, string> visit, HashSet<string> engineNotes, CancellationToken ct)
    {
        var run = plan.Run!;
        var allowed = plan.Allowed;
        var query = from e in db.Set<PayRunEmployee>().AsNoTracking()
                    join emp in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals emp.Id
                    where e.PayRunId == run.Id && e.Status == "calculated" && allowed.Contains(e.EmploymentId)
                    select new { e.EmploymentId, emp.EmployeeNo, e.Snapshot };
        if (after is not null)
        {
            query = query.Where(x => x.EmployeeNo.CompareTo(after) > 0);
        }

        var rows = await query.OrderBy(x => x.EmployeeNo).Take(take).ToListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var stored = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(row.Snapshot));
            if (stored.EngineVersion != PayEngine.Version)
            {
                engineNotes.Add(stored.EngineVersion);
            }

            var current = RetroRules.Current(stored);
            var before = PayEngine.Calculate(current, plan.Calculators);
            var snapshot = current;
            var changed = false;
            foreach (var step in plan.Steps.Where(x => x.Applies is null || x.Applies.Contains(row.EmploymentId)))
            {
                if (await step.Apply(snapshot, ct).ConfigureAwait(false) is { } next)
                {
                    snapshot = next;
                    changed = true;
                }
            }

            var after1 = changed ? PayEngine.Calculate(snapshot, plan.Calculators) : before;
            if (plan.Removed.Contains(row.EmploymentId))
            {
                visit(WhatIfRules.Compare(row.EmploymentId, before, null, hypothetical: false, removed: true), row.EmployeeNo);
            }
            else
            {
                visit(WhatIfRules.Compare(row.EmploymentId, before, after1, hypothetical: false, removed: false), row.EmployeeNo);
            }

            var number = 0;
            foreach (var add in plan.Additions.Where(a => a.Template == row.EmploymentId))
            {
                for (var k = 1; k <= add.Count; k++)
                {
                    number++;
                    var id = WhatIfRules.HypotheticalId(row.EmploymentId, number);
                    var clone = PayEngine.Calculate(WhatIfRules.Clone(snapshot, id), plan.Calculators);
                    plan.EmployeeNos[id] = row.EmployeeNo + "+" + number.ToString(CultureInfo.InvariantCulture);
                    visit(WhatIfRules.Compare(id, null, clone, hypothetical: true, removed: false), plan.EmployeeNos[id]);
                }
            }
        }

        return rows.Count == take ? rows[^1].EmployeeNo : null;
    }

    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
    // The answer.
    // ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------

    private static List<string> Notes(HashSet<string> storedVersions)
    {
        var notes = new List<string> { "hrm.pay.whatif.note.same_snapshot", "hrm.pay.whatif.note.recovery_cap", "hrm.pay.whatif.note.inputs_frozen", "hrm.pay.whatif.note.nothing_written" };
        if (storedVersions.Count > 0)
        {
            notes.Add("hrm.pay.whatif.note.engine_version");
        }

        return notes;
    }

    private static Dictionary<string, object?> Person(WhatIfPerson p, IReadOnlyDictionary<Guid, string> numbers) => new(StringComparer.Ordinal)
    {
        ["employmentId"] = p.Hypothetical ? null : p.EmploymentId,
        ["employeeNo"] = numbers.GetValueOrDefault(p.EmploymentId),
        ["hypothetical"] = p.Hypothetical,
        ["removed"] = p.Removed,
        ["changed"] = p.Changed,
        ["comparable"] = p.Comparable,
        ["before"] = Totals(p.Before),
        ["after"] = Totals(p.After),
        ["netDifference"] = M(p.NetDifference),
        ["lines"] = p.Lines.Select(l => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["componentId"] = l.ComponentId,
            ["code"] = l.Code,
            ["kind"] = l.Kind,
            ["statutory"] = l.Statutory,
            ["before"] = M(l.Before),
            ["after"] = M(l.After),
            ["difference"] = M(l.Difference),
        }).ToList(),
        ["problems"] = p.Problems.Select(x => new Dictionary<string, object?> { ["key"] = x.Key, ["subject"] = x.Subject }).ToList(),
        ["steps"] = p.Steps.Select(s => new Dictionary<string, object?> { ["component"] = s.Component, ["step"] = s.Step, ["text"] = s.Text }).ToList(),
    };

    private static Dictionary<string, object?> Totals(WhatIfTotals t, WhatIfTotals? minus = null)
    {
        var d = minus is null ? t : new WhatIfTotals(t.Gross - minus.Gross, t.Reimbursements - minus.Reimbursements, t.Deductions - minus.Deductions, t.Net - minus.Net, t.EmployerCost - minus.EmployerCost);
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["gross"] = M(d.Gross),
            ["reimbursements"] = M(d.Reimbursements),
            ["deductions"] = M(d.Deductions),
            ["net"] = M(d.Net),
            ["employerCost"] = M(d.EmployerCost),
        };
    }

    private static string M(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
