using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.OffCycle;

/// <summary>
/// The held salaries a <c>held_release</c> run pays (slice S1.62b Build item 10; FR-HRM-PAY-09, FR-XM-05): for every hold reserved for the run (<c>release_run_id</c>), the net of
/// the held result exactly as its locked run worked it out, as an amount of the component the run was made with (its <c>created</c> stage entry), dated by the held period
/// (<see cref="PayInputItem.PeriodStart"/>, so the line names the period it pays). The engine passes it on unchanged (<see cref="PayMemberScopes.PassThrough"/>): no
/// recalculation, no tax, no contribution. Only held-release runs are served.
/// </summary>
internal sealed class HeldReleaseInputProvider(HrmDbContext db) : IPayInputProvider
{
    public const string ProviderCode = "held_release";
    public const string Source = "hrm.salary_holds";

    public string Code => ProviderCode;

    public bool Serves(string runKind, bool full) => runKind == PayRunKinds.HeldRelease;

    public async Task<IReadOnlyList<PayInputItem>> ForAsync(PayInputRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == request.PayRunId, cancellationToken).ConfigureAwait(false);
        if (run is null || run.Kind != PayRunKinds.HeldRelease || ComponentOf(run) is not { } component)
        {
            return [];
        }

        var ids = request.EmploymentIds.ToList();
        var held = await (from h in db.Set<SalaryHold>().AsNoTracking()
                          join r in db.Set<PayRun>().AsNoTracking() on h.HeldFromRunId equals r.Id
                          join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                          join x in db.Set<PayResult>().AsNoTracking() on new { RunId = r.Id, h.EmploymentId } equals new { RunId = x.PayRunId, x.EmploymentId }
                          where h.ReleaseRunId == run.Id && ids.Contains(h.EmploymentId)
                          orderby h.EmploymentId, p.StartDate, h.Id
                          select new { h.Id, h.EmploymentId, x.Net, p.StartDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. held.Select(h => new PayInputItem(h.EmploymentId, ProviderCode, Source, h.Id, ComponentId: component, Amount: h.Net, PeriodStart: h.StartDate))];
    }

    public Task ConsumedAsync(PayInputsConsumed consumed, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The component a held-release run pays with, from its <c>created</c> stage entry.</summary>
    public static Guid? ComponentOf(PayRun run) =>
        PayCalculator.Entries(run.StageLog).FirstOrDefault(e => e["stage"]?.GetValue<string>() == "created")?["releaseComponentId"] is { } node
        && Guid.TryParse(node.GetValue<string>(), out var id) ? id : null;
}
