using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// The read-only tax services of slice S1.36b (Build items 10 and 11; GHR-08, the acceptance criterion of spec 06a section 17, PAY-32, GHR-06).
/// <para><b>Preview</b> (<c>POST /api/hrm/pay/tax/preview</c>): for a calculated or later run, each chosen employee's stored snapshot is calculated twice by the same pure
/// engine: as stored, and with the given versions put in place of what was frozen (a statutory table version replaces the table of its code; a <c>tax_rule</c> policy
/// version replaces the rule, and the tables it names that were not frozen are read as the calculator would). Old and new income tax per employee and the totals are
/// answered; nothing is written but the access-log entry (the request runs on no transaction and saves nothing else). Needs <c>hrm.pay.tax.preview</c>, the run in scope;
/// only employees whose result is in the caller's results scope with its salary class are calculated (review S1.36b finding 5).</para>
/// <para><b>Explanation</b> (<c>GET /api/hrm/pay-results/{id}/tax-explanation</c>): the figures of one result's income tax (<see cref="TaxBreakdown"/>), recalculated from
/// its stored snapshot, for the plain-language trace; the trace permission and the salary class, as the trace.</para>
/// </summary>
internal sealed partial class TaxPreviewService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IEnumerable<IStatutoryCalculator> calculators,
    Erp.BuildingBlocks.Domain.Time.IClock clock,
    ICurrentActor actor,
    Erp.Kernel.Contracts.Settings.ISettings settingsReader,
    Erp.Kernel.Contracts.Access.IHeldChanges held,
    IFieldEncryptorProvider keys,
    ICallerAccess caller) : ITaxPreviewService
{
    /// <summary>A tenant-wide table version asked for, or approved, without a grant for all companies (review S1.36b finding 6).</summary>
    public const string TenantWide = "errors.hrm.tax.table_tenant_wide_grant";

    public const string RunNotCalculated = "errors.hrm.tax.preview_run_not_calculated";
    public const string VersionUnknown = "errors.hrm.tax.preview_version_unknown";
    public const string TooMany = "errors.hrm.tax.preview_too_many";
    public const string SalaryClass = "errors.hrm.tax.salary_class_required";

    /// <summary>The most employees one preview recalculates (the section 17 criterion asks for 20 samples).</summary>
    public const int MostEmployees = 500;

    private static readonly string[] Calculated = ["calculated", "validated", "in_review", "approved", "locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PreviewAsync(TaxPreviewInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Preview, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.RunId is null)
        {
            errors["runId"] = [TaxDeclarationRules.Required];
        }

        if (input.VersionIds is not { Count: > 0 })
        {
            errors["versionIds"] = [TaxDeclarationRules.Required];
        }

        if ((input.EmploymentIds?.Count ?? 0) > MostEmployees)
        {
            errors["employmentIds"] = [TooMany];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var run = await (await scope.ApplyActionAsync(db.Set<PayRun>().AsNoTracking().Where(r => r.Id == input.RunId), PayRunAccess.Scope, TaxPermissions.Preview, Source, ct).ConfigureAwait(false))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (run is null)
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

        var map = await fields.ForAsync(PayResultAccess.Fields, "read", run.CompanyId, ct).ConfigureAwait(false);
        if (map.Of("tax_ytd") < FieldAccessLevel.ReadOnly)
        {
            return PeopleResult.Forbidden(SalaryClass);
        }

        // The versions: statutory table versions (of the run's company or tenant-wide) and tax_rule policy versions (of the run's company).
        var ids = input.VersionIds!.Distinct().ToList();
        var tableHeads = await db.Set<StatutoryTable>().AsNoTracking().Where(t => ids.Contains(t.Id) && (t.CompanyId == null || t.CompanyId == run.CompanyId)).ToListAsync(ct).ConfigureAwait(false);
        var rules = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                           join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                           where ids.Contains(v.Id) && p.PolicyType == TaxRulePolicy.PolicyType && p.CompanyId == run.CompanyId
                           select new { v.Id, p.Code, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        var unknown = ids.Where(id => tableHeads.All(t => t.Id != id) && rules.All(r => r.Id != id)).ToList();
        if (unknown.Count > 0 || rules.Count > 1)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["versionIds"] = [VersionUnknown] });
        }

        var tables = new List<SnapshotTable>();
        foreach (var head in tableHeads)
        {
            tables.Add((await TaxCalculator.VersionAsync(db, head, ct).ConfigureAwait(false)).Table);
        }

        TaxRule? rule = null;
        if (rules.Count == 1)
        {
            try
            {
                rule = TaxRulePolicy.Read(rules[0].Parameters.RootElement);
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["versionIds"] = [TaxCalculation.RuleInvalid] });
            }
        }

        // Only employees whose result the caller may read, with the salary class of that result (review S1.36b finding 5: as the run's results list).
        var visible = await (await scope.ApplyAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.PayRunId == run.Id), PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var resolved = await plan.ResolveAsync(visible, Source, ct).ConfigureAwait(false);
        var allowed = visible.Where((r, i) => resolved[i].Of("tax_ytd") >= FieldAccessLevel.ReadOnly).Select(r => r.EmploymentId).Distinct().ToList();
        var employees = db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status == "calculated" && allowed.Contains(e.EmploymentId));
        if (input.EmploymentIds is { Count: > 0 } chosen)
        {
            employees = employees.Where(e => chosen.Contains(e.EmploymentId));
        }

        var rows = await (from e in employees
                          join emp in db.Set<Employment>().AsNoTracking() on e.EmploymentId equals emp.Id
                          orderby emp.EmployeeNo, e.EmploymentId
                          select new { e.EmploymentId, emp.EmployeeNo, e.Snapshot }).Take(MostEmployees + 1).ToListAsync(ct).ConfigureAwait(false);
        var truncated = rows.Count > MostEmployees;
        var answers = new List<object>();
        decimal totalOld = 0m, totalNew = 0m;
        var tableDayCache = new Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?>();
        var tenantWide = tableHeads.Where(t => t.CompanyId is null).Select(t => t.Id).ToHashSet();
        var companyOwned = new Dictionary<Guid, bool>();
        foreach (var row in rows.Take(MostEmployees))
        {
            var snapshot = PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(row.Snapshot));
            var before = Tax(snapshot);
            var changed = await SubstituteAsync(db, snapshot, rules.Count == 1 ? (rules[0].Id, rules[0].Code, rule!) : null, tables, tenantWide, run.CompanyId, tableDayCache, companyOwned, ct).ConfigureAwait(false);
            var after = changed is null ? before : Tax(changed);
            if (before.Amount is { } o && after.Amount is { } n)
            {
                totalOld += o;
                totalNew += n;
            }

            answers.Add(new
            {
                employmentId = row.EmploymentId,
                employeeNo = row.EmployeeNo,
                oldTax = Money(before.Amount),
                newTax = Money(after.Amount),
                difference = before.Amount is { } a && after.Amount is { } b ? Money(b - a) : null,
                oldProblem = before.Problem,
                newProblem = after.Problem,
            });
        }

        await accessLog.RecordAsync("hrm.pay_results", null, ["tax"], "view", answers.Count, ct).ConfigureAwait(false); // salary figures of each employee (FR-KRN-AUD-02)
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            runId = run.Id,
            runNo = run.RunNo,
            currencyCode = run.CurrencyCode,
            versions = tableHeads.Select(t => new { id = t.Id, kind = "table", code = t.Code, validFrom = (DateOnly?)t.ValidFrom }).Concat(rules.Select(r => new { id = r.Id, kind = "tax_rule", code = r.Code, validFrom = (DateOnly?)null })).ToList(),
            employees = answers,
            truncated,
            totals = new { employees = answers.Count, oldTax = Money(totalOld), newTax = Money(totalNew), difference = Money(totalNew - totalOld) },
        });
    }

    public async Task<PeopleResult> ExplainAsync(Guid resultId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.TraceRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var result = await (await scope.ApplyActionAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.Id == resultId), PayResultAccess.Scope, PayRunPermissions.TraceRead, Source, ct).ConfigureAwait(false))
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (result is null)
        {
            return PeopleResult.NotFound;
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if ((await plan.ResolveAsync([result], Source, ct).ConfigureAwait(false))[0].Of("tax_ytd") < FieldAccessLevel.ReadOnly)
        {
            return PeopleResult.Forbidden(SalaryClass);
        }

        // The trace is a restricted field of its own (S1.84a, R-2282): a role that hides restricted fields shows it only by a rule that names it.
        if ((await fields.PlanAsync(Access.HrmFieldResources.PayTrace, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false)).OfCovered(result).Of(Access.HrmFieldResources.PayTraceField) < FieldAccessLevel.ReadOnly)
        {
            return PeopleResult.Forbidden();
        }

        var stored = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == result.PayRunId && e.EmploymentId == result.EmploymentId).Select(e => e.Snapshot).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        await accessLog.RecordAsync("hrm.pay_traces", resultId, ["trace"], "view", 1, ct).ConfigureAwait(false); // the same salary figures as the trace (FR-KRN-AUD-02)
        var snapshot = stored is null ? null : PaySnapshotCodec.Read(PaySnapshotCodec.Unpack(stored));
        var outcome = snapshot is null ? new Taxed(null, TaxCalculation.NotFrozen, null) : Tax(snapshot); // a result without its stored snapshot has nothing to explain
        var frozen = snapshot is null ? null : Frozen(snapshot);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            resultId,
            payRunId = result.PayRunId,
            employmentId = result.EmploymentId,
            taxYear = result.TaxYear,
            amount = Money(outcome.Amount),
            problem = outcome.Problem,
            rule = frozen?.PolicyCode,
            ruleVersionId = frozen?.PolicyVersionId,
            projection = frozen?.Rule?.Projection,
            tables = frozen?.Tables.Select(t => new { code = t.Code, versionId = t.TableId, validFrom = t.ValidFrom, kind = t.Kind }).ToList(),
            breakdown = outcome.Breakdown is { } b ? Breakdown(b) : null,
        });
    }

    // ------------------------------------------------------------------ parts

    private sealed record Taxed(decimal? Amount, string? Problem, TaxBreakdown? Breakdown);

    /// <summary>The income tax of a snapshot by the same pure engine, with every registered calculator but the income tax one replaced by a capturing copy.</summary>
    private Taxed Tax(PaySnapshot snapshot)
    {
        var capture = new CapturingTax();
        var registered = calculators.Where(c => c.Code != TaxCalculation.IncomeTaxFlag).Append(capture).ToList();
        var calc = PayEngine.Calculate(snapshot, registered);
        var taxComponents = snapshot.Components.Where(c => c.Versions.Any(v => v.Flags.TryGetValue(TaxCalculation.IncomeTaxFlag, out var on) && on)).Select(c => c.ComponentId).ToHashSet();
        if (capture.Outcome is null)
        {
            return new Taxed(null, calc.Problems.Count > 0 ? calc.Problems[0].Key : TaxCalculation.NotFrozen, null);
        }

        var line = calc.Lines.Where(l => taxComponents.Contains(l.ComponentId)).Sum(l => l.Amount);
        return capture.Outcome.Problem is { } p ? new Taxed(null, p, null) : new Taxed(line, null, capture.Outcome.Breakdown);
    }

    private static TaxFrozen? Frozen(PaySnapshot s) =>
        s.Statutory.TryGetValue(TaxCalculation.IncomeTaxFlag, out var f) && f.ValueKind == JsonValueKind.Object ? f.Deserialize<TaxFrozen>(PaySnapshotCodec.Options) : null;

    /// <summary>The snapshot with the given versions in place of the frozen ones; null when it froze no tax data (nothing to substitute).</summary>
    internal static async Task<PaySnapshot?> SubstituteAsync(HrmDbContext db, PaySnapshot s, (Guid Id, string Code, TaxRule Rule)? rule, IReadOnlyList<SnapshotTable> tables, HashSet<Guid> tenantWide, Guid company,
        Dictionary<(string Code, DateOnly On), FrozenStatutoryTable?> cache, Dictionary<Guid, bool> companyOwned, CancellationToken ct)
    {
        if (Frozen(s) is not { Problem: null, Rule: not null } frozen)
        {
            return null;
        }

        var useRule = rule?.Rule ?? frozen.Rule;
        var byCode = frozen.Tables.ToDictionary(t => t.Code, StringComparer.Ordinal);
        foreach (var t in tables)
        {
            // A tenant-wide version never replaces the company's own version of the code, as in the real calculation (review S1.36b finding 10).
            if (tenantWide.Contains(t.TableId) && byCode.TryGetValue(t.Code, out var frozenTable))
            {
                if (!companyOwned.TryGetValue(frozenTable.TableId, out var own))
                {
                    own = await db.Set<StatutoryTable>().AsNoTracking().AnyAsync(x => x.Id == frozenTable.TableId && x.CompanyId != null, ct).ConfigureAwait(false);
                    companyOwned[frozenTable.TableId] = own;
                }

                if (own)
                {
                    continue;
                }
            }

            byCode[t.Code] = t;
        }

        if (rule is not null)
        {
            // Tables the new rule names that were not frozen: read as the calculator would (the version its table date picks, the company's before the tenant-wide one).
            var day = useRule.TableDate == TaxRulePolicy.TaxYearStart ? PayPeriodRules.TaxYearStart(frozen.TaxYear, useRule.TaxYearStartMonth) : s.Run.PeriodEnd;
            foreach (var code in useRule.TableCodes().Where(c => !byCode.ContainsKey(c)))
            {
                if (!cache.TryGetValue((code, day), out var loaded))
                {
                    loaded = await StatutoryTableReader.InForceAsync(db, company, code, day, ct).ConfigureAwait(false);
                    cache[(code, day)] = loaded;
                }

                if (loaded is not null)
                {
                    byCode[code] = loaded.Table;
                }
            }
        }

        var replaced = frozen with
        {
            Rule = useRule,
            PolicyVersionId = rule?.Id ?? frozen.PolicyVersionId,
            PolicyCode = rule?.Code ?? frozen.PolicyCode,
            Tables = [.. byCode.Values.Where(t => useRule.TableCodes().Contains(t.Code, StringComparer.Ordinal)).OrderBy(t => t.Code, StringComparer.Ordinal)],
        };
        var statutory = new Dictionary<string, JsonElement>(s.Statutory, StringComparer.Ordinal)
        {
            [TaxCalculation.IncomeTaxFlag] = JsonSerializer.SerializeToElement(replaced, PaySnapshotCodec.Options),
        };
        return s with { Statutory = statutory };
    }

    private static string? Money(decimal? value) => value?.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Breakdown(TaxBreakdown b) => new()
    {
        ["thisPeriodRegular"] = Money(b.ThisPeriodRegular),
        ["thisPeriodInMonth"] = Money(b.ThisPeriodInMonth),
        ["thisPeriodAveraged"] = Money(b.ThisPeriodAveraged),
        ["thisPeriodSeparate"] = Money(b.ThisPeriodSeparate),
        ["thisPeriodExempt"] = Money(b.ThisPeriodExempt),
        ["earlierTaxable"] = Money(b.EarlierTaxable),
        ["earlierSeparateIncome"] = Money(b.EarlierSeparateIncome),
        ["previousIncome"] = Money(b.PreviousIncome),
        ["previousTax"] = Money(b.PreviousTax),
        ["projected"] = Money(b.Projected),
        ["periodsLeft"] = b.PeriodsLeft,
        ["exemptByCap"] = Money(b.ExemptByCap),
        ["creditsAgainstIncome"] = Money(b.CreditsAgainstIncome),
        ["annualIncome"] = Money(b.AnnualIncome),
        ["creditsAgainstTax"] = Money(b.CreditsAgainstTax),
        ["annualTax"] = Money(b.AnnualTax),
        ["averagedExtraTax"] = Money(b.AveragedExtraTax),
        ["taxDeducted"] = Money(b.TaxDeducted),
        ["separateTax"] = Money(b.SeparateTax),
        ["amount"] = Money(b.Amount),
        ["trueUp"] = b.TrueUp,
        ["refund"] = b.Refund,
    };

    /// <summary>The income tax calculator's pure calculation, keeping its outcome (the same arithmetic as <see cref="TaxCalculator"/>).</summary>
    private sealed class CapturingTax : IStatutoryCalculator
    {
        public TaxOutcome? Outcome { get; private set; }

        public string Code => TaxCalculation.IncomeTaxFlag;

        public bool AppliesTo(StatutoryComponent component) =>
            component is not null && component.Flags.TryGetValue(TaxCalculation.IncomeTaxFlag, out var on) && on;

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The preview never freezes.");

        public StatutoryOutcome Calculate(StatutoryContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var frozen = context.Frozen is { ValueKind: JsonValueKind.Object } element ? element.Deserialize<TaxFrozen>(PaySnapshotCodec.Options) : null;
            Outcome = TaxCalculation.Calculate(frozen, context.Lines, context.PeriodStart);
            return new StatutoryOutcome(Outcome.Amount, Outcome.Problem, Outcome.Steps, Outcome.Facts, Outcome.Refund);
        }
    }
}
