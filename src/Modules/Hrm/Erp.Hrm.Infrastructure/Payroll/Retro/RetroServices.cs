using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Payroll.Retro;

/// <summary>Registration of the retroactive differences of slice S1.39a (both hosts: the provider, the consumer and the impact answer; the worker host adds the job).</summary>
public static class RetroServices
{
    public static IServiceCollection AddHrmRetro(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPayInputProvider, RetroInputProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventConsumer, RetroCauseConsumer>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEmploymentChangeImpact, RetroImpact>());
        services.TryAddScoped<IRetroService, RetroPreviewService>();
        return services;
    }

    /// <summary>The worker host's part: the job <c>hrm.retro_calculate</c>.</summary>
    public static IServiceCollection AddHrmRetroWorker(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHrmRetro();
        if (!services.Any(d => d.ServiceType == typeof(IJobHandler) && d.ImplementationType == typeof(RetroCalculateJob)))
        {
            services.AddSingleton<IJobHandler, RetroCalculateJob>();
        }

        return services;
    }

    /// <summary>An HR context on the caller's connection and transaction (the dispatcher's or the job chunk's).</summary>
    internal static async Task<HrmDbContext> OnAsync(IServiceProvider services, DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        return db;
    }
}

/// <summary>
/// The payroll answer to a backdated employment change (slice S1.39a Build item 5, GHR-04, FR-XM-26; contract <see cref="IEmploymentChangeImpact"/>): the pay periods from
/// the first affected day that a final regular run paid the employee in are locked, and their difference is paid as arrears in the next open run; periods whose run is
/// still open are calculated again. For a move to another company it names an open early salary payment. The per-component difference of one employee is the preview (<c>POST /api/hrm/pay/retro/preview</c>). Read only.
/// </summary>
internal sealed class RetroImpact(HrmDbContext db) : IEmploymentChangeImpact
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public string ModuleCode => "payroll";

    public async Task<EmploymentImpactAnswer> AnalyseAsync(EmploymentChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var runs = await (from r in db.Set<PayRun>().AsNoTracking()
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          join e in db.Set<PayRunEmployee>().AsNoTracking() on r.Id equals e.PayRunId
                          where e.EmploymentId == change.EmploymentId && r.Kind == "regular" && r.Status != "cancelled" && e.Status != "excluded" && p.EndDate >= change.EarliestDate
                          orderby p.StartDate
                          select new { p.StartDate, p.EndDate, r.Status }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var periods = runs.Select(r => new Erp.Hrm.Contracts.Employments.AffectedPeriod("payroll", r.StartDate, r.EndDate, Final.Contains(r.Status))).Distinct().ToList();
        var notes = new List<string>();
        if (periods.Any(p => p.Locked))
        {
            notes.Add(RetroService.ImpactArrears);
        }

        if (periods.Any(p => !p.Locked))
        {
            notes.Add(RetroService.ImpactRecalculate);
        }

        // S1.82a (review M5, R-2179c): money paid early stays with the employment it was paid in, so nobody moves to another company while it is open (FR-XM-30).
        List<string>? open = change.CarryOver is not null && await EarlySalary.EarlySalaryLedger.HoldsAsync(db, change.EmploymentId, cancellationToken).ConfigureAwait(false) ? [RetroService.OpenEarlyPayment] : null;
        return new EmploymentImpactAnswer(ModuleCode, periods, null, notes, open);
    }
}

/// <summary>
/// The preview of one employee's retroactive differences (slice S1.39a Build items 1 and 5; GHR-04, GHR-06, FR-KRN-AUD-02): permission <c>hrm.pay.results.read</c>, the
/// employee's results in the caller's results scope with the salary class (else forbidden), the reveal access-logged. Each locked period is worked out as the true-up
/// would (<see cref="RetroTrueUp"/>, nothing written): with the facts as they stand, or with a proposed revision in place of the compensation from its first day.
/// </summary>
internal sealed class RetroPreviewService(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IEnumerable<IStatutoryCalculator> calculators,
    IClock clock,
    ICurrentActor actor) : IRetroService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> PreviewAsync(RetroPreviewInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PayRunPermissions.ResultsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.EmploymentId is null)
        {
            errors["employmentId"] = [RetroService.EmploymentRequired];
        }

        if (input.Proposal is { } pr)
        {
            if (pr.ValidFrom is null)
            {
                errors["proposal.validFrom"] = [RetroService.ValidFromRequired];
            }

            if ((pr.Lines ?? []).Any(l => l.ComponentId is null))
            {
                errors["proposal.lines"] = [RetroService.ComponentRequired];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var employmentId = input.EmploymentId!.Value;

        // The employee's results the caller may read, with the salary class of each (as the run's results list); none: not found.
        var visible = await (await scope.ApplyActionAsync(db.Set<PayResult>().AsNoTracking().Where(r => r.EmploymentId == employmentId), PayResultAccess.Scope, PayRunPermissions.ResultsRead, Source, ct).ConfigureAwait(false))
            .ToListAsync(ct).ConfigureAwait(false);
        if (visible.Count == 0)
        {
            return PeopleResult.NotFound;
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var resolved = await plan.ResolveAsync(visible, Source, ct).ConfigureAwait(false);
        if (resolved.Any(r => r.Of("net") < FieldAccessLevel.ReadOnly))
        {
            return PeopleResult.Forbidden(RetroService.SalaryClass);
        }

        var companyId = visible[0].CompanyId;
        Func<PayPeriod, RetroFacts, RetroFacts>? adjust = null;
        if (input.Proposal is { } proposal)
        {
            var validFrom = proposal.ValidFrom!.Value;
            var current = await db.Set<CompensationAssignment>().AsNoTracking().Where(c => c.EmploymentId == employmentId && c.ValidFrom <= validFrom && (c.ValidTo == null || c.ValidTo > validFrom))
                .OrderByDescending(c => c.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var structureId = proposal.StructureId ?? current?.StructureId;
            if (structureId is null || !await db.Set<SalaryStructure>().AsNoTracking().AnyAsync(s => s.Id == structureId && s.CompanyId == companyId, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["proposal.structureId"] = [RetroService.StructureUnknown] });
            }

            var currency = current?.CurrencyCode ?? (await db.Set<PayRun>().AsNoTracking().Where(r => r.Id == visible[0].PayRunId).Select(r => r.CurrencyCode).FirstAsync(ct).ConfigureAwait(false));
            var lines = (proposal.Lines ?? []).Select(l => new SnapshotCompensationLine(l.ComponentId!.Value, l.Amount, l.Percent, l.Units)).OrderBy(l => l.ComponentId).ToList();
            var structure = await PaySnapshotBuilder.StructureFactsAsync(db, companyId, structureId.Value, validFrom, DateOnly.MaxValue.AddDays(-1), ct).ConfigureAwait(false);
            adjust = (period, facts) =>
            {
                if (period.EndDate < validFrom)
                {
                    return facts;
                }

                var kept = (facts.Compensation ?? []).Where(c => c.ValidFrom < validFrom)
                    .Select(c => c.ValidTo is null || c.ValidTo > validFrom ? c with { ValidTo = validFrom } : c).ToList();
                kept.Add(new SnapshotCompensation(Guid.Empty, structureId.Value, validFrom, null, currency, lines));
                return facts with
                {
                    Compensation = kept,
                    StructureRows = [.. facts.StructureRows, .. structure.Rows.Where(r => facts.StructureRows.All(x => x.Id != r.Id))],
                    Components = [.. facts.Components, .. structure.Components.Where(c => facts.Components.All(x => x.ComponentId != c.ComponentId))],
                };
            };
        }

        // Only the runs whose results the caller may read, and at most the latest MostPeriods final periods of them (review S1.39a finding 6).
        var visibleRuns = visible.Select(r => r.PayRunId).Distinct().ToList();
        var final = new[] { "locked", "paid", "posted", "closed" };
        var latest = await (from r in db.Set<PayRun>().AsNoTracking()
                            join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                            where visibleRuns.Contains(r.Id) && r.Kind == "regular" && final.Contains(r.Status)
                            orderby p.StartDate descending
                            select p.StartDate).Take(RetroService.MostPeriods).ToListAsync(ct).ConfigureAwait(false);
        var earliest = latest.Count == RetroService.MostPeriods ? latest[^1] : DateOnly.MinValue;
        var asked = input.From ?? input.Proposal?.ValidFrom ?? DateOnly.MinValue;
        var from = asked > earliest ? asked : earliest;
        var trueUp = new RetroTrueUp(db, [.. calculators.OrderBy(c => c.Code, StringComparer.Ordinal)]);
        var outcome = await trueUp.RunAsync(employmentId, from, null, new RetroCause(RetroRules.Causes.Job, null), actor.UserId, clock.UtcNow, write: false, adjust, ct, onlyRuns: visibleRuns).ConfigureAwait(false);
        var periods = outcome.Periods.ToList();
        await accessLog.RecordAsync("hrm.pay_results", employmentId, ["retro"], "view", periods.Count, ct).ConfigureAwait(false); // salary figures of the employee (FR-KRN-AUD-02, review finding 5)
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId,
            from = from == DateOnly.MinValue ? null : RetroTrueUp.Iso(from),
            periods = periods.Select(p => new
            {
                payPeriodId = p.PayPeriodId,
                runId = p.RunId,
                runNo = p.RunNo,
                start = RetroTrueUp.Iso(p.Start),
                end = RetroTrueUp.Iso(p.End),
                problems = p.Problems.Select(x => new { key = x.Key, subject = x.Subject }).ToList(),
                differences = p.Differences.Select(d => new { componentId = d.ComponentId, code = d.Code, kind = d.Kind, paid = d.Paid, shouldBe = d.WhatIf, adjusted = d.Adjusted, difference = d.Amount }).ToList(),
                steps = p.Steps.Select(s => new { component = s.Component, step = s.Step, text = s.Text }).ToList(),
            }).ToList(),
            totals = periods.SelectMany(p => p.Differences).GroupBy(d => (d.ComponentId, d.Code, d.Kind)).OrderBy(g => g.Key.Code, StringComparer.Ordinal)
                .Select(g => new { componentId = g.Key.ComponentId, code = g.Key.Code, kind = g.Key.Kind, difference = g.Sum(d => d.Amount) }).ToList(),
        });
    }
}
