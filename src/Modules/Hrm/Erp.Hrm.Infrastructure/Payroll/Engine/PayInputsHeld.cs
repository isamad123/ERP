using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>One-time inputs that wait, as they are kept sealed in the request: the lines, and the import batch they came with.</summary>
internal sealed record HeldPayInputs(IReadOnlyList<PayInputLine>? Items, Guid? ImportBatchId = null);

/// <summary>The cancellation of an input in force that waits.</summary>
internal sealed record HeldPayInputCancel(Guid InputId);

/// <summary>One request of a pay period that waits for a payroll manager: lines to enter, or an input to cancel.</summary>
internal sealed record WaitingPayInputs(Guid RequestId, Guid RequestedBy, DateTimeOffset? RequestedAt, IReadOnlyList<PayInputLine> Items, Guid? CancelsInputId);

/// <summary>
/// What waits for a payroll manager in a pay period (R-3415, R-3612; FR-HRM-PAY-07, -11, -38): the payroll run, its validation, the readiness list and the page of one-time inputs read it here, so
/// an entry or a cancellation nobody has decided is never forgotten. Read on the kernel's own connection; the services are resolved when used, because the held-change service needs every handler.
/// </summary>
internal static class PayInputsHeld
{
    public static async Task<IReadOnlyList<WaitingPayInputs>> OfPeriodAsync(HrmDbContext db, IServiceProvider services, Guid payPeriodId, CancellationToken ct)
    {
        var held = services.GetRequiredService<IHeldChanges>();
        var entries = await held.ContentAsync(PayHeldChanges.InputsKind, payPeriodId, ct).ConfigureAwait(false);
        var cancels = await held.ContentAsync(PayHeldChanges.InputCancelKind, payPeriodId, ct).ConfigureAwait(false);
        if (entries.Count + cancels.Count == 0)
        {
            return [];
        }

        var enc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false);
        var inputs = cancels.Select(e => (Change: e, Input: PayHeldChanges.Open<HeldPayInputCancel>(enc, e.Payload)?.InputId)).Where(x => x.Input is not null).ToList();
        var ids = inputs.Select(x => x.Input!.Value).ToList();
        // Somebody who approves pay may have cancelled the input meanwhile: then nothing is left to decide for the run.
        var still = ids.Count == 0 ? [] : (await db.Set<PayInput>().AsNoTracking().Where(i => ids.Contains(i.Id) && i.Status != "cancelled").Select(i => i.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        return
        [
            .. entries.Select(e => new WaitingPayInputs(e.RequestId, e.RequestedBy, e.RequestedAt, PayHeldChanges.Open<HeldPayInputs>(enc, e.Payload)?.Items ?? [], null)),
            .. inputs.Where(x => still.Contains(x.Input!.Value)).Select(x => new WaitingPayInputs(x.Change.RequestId, x.Change.RequestedBy, x.Change.RequestedAt, [], x.Input)),
        ];
    }

    /// <summary>The inputs in force whose cancellation waits. A calculation leaves them out until somebody decided: approved, nothing was paid; rejected, the lock sends the run back to take them.</summary>
    public static async Task<IReadOnlyList<Guid>> CancellingAsync(HrmDbContext db, IServiceProvider services, Guid payPeriodId, CancellationToken ct) =>
        [.. (await OfPeriodAsync(db, services, payPeriodId, ct).ConfigureAwait(false)).Select(w => w.CancelsInputId).OfType<Guid>()];

    /// <summary>
    /// The employees among <paramref name="employmentIds"/> with something undecided that this run would pay or leave out: entries of a run that pays the period, and cancellations of the inputs
    /// the run takes.
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> OfRunAsync(HrmDbContext db, IServiceProvider services, PayRun run, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var waiting = await OfPeriodAsync(db, services, run.PayPeriodId, ct).ConfigureAwait(false);
        var found = new HashSet<Guid>();
        if (waiting.Count == 0)
        {
            return found;
        }

        var full = PayRunKinds.PaysPeriod(run.Kind);
        if (full)
        {
            found.UnionWith(waiting.SelectMany(w => w.Items).Select(i => i.EmploymentId).OfType<Guid>());
        }

        var cancelling = waiting.Select(w => w.CancelsInputId).OfType<Guid>().ToList();
        if (cancelling.Count > 0)
        {
            var inputs = db.Set<PayInput>().AsNoTracking().Where(i => cancelling.Contains(i.Id) && (i.Status == "pending" || (i.Status == "consumed" && i.ConsumedByRunId == run.Id)));
            found.UnionWith(await PayInputRowsProvider.Takeable(inputs, run.Id, full).Select(i => i.EmploymentId).ToListAsync(ct).ConfigureAwait(false));
        }

        found.IntersectWith(employmentIds);
        return found;
    }
}

/// <summary>
/// <c>inputs_decided</c> (R-3612; FR-HRM-PAY-38, -07): nothing of the period's one-time inputs waits for a payroll manager. The count is the number of lines and cancellations that wait; the
/// employees are named as far as the reader may see them.
/// </summary>
internal sealed class InputsDecidedCheck(HrmDbContext db, IDataScopeFilter scope, IServiceProvider services) : IPayReadinessCheck
{
    public string Code => "inputs_decided";

    public async Task<ReadinessOutcome> CheckAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var waiting = await PayInputsHeld.OfPeriodAsync(db, services, context.PeriodId, cancellationToken).ConfigureAwait(false);
        if (waiting.Count == 0)
        {
            return new ReadinessOutcome(ReadinessStatus.Passed);
        }

        var cancelling = waiting.Select(w => w.CancelsInputId).OfType<Guid>().ToList();
        var people = waiting.SelectMany(w => w.Items).Select(i => i.EmploymentId).OfType<Guid>()
            .Concat(await db.Set<PayInput>().AsNoTracking().Where(i => cancelling.Contains(i.Id)).Select(i => i.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false)).Distinct().ToList();
        var source = new Erp.BuildingBlocks.Infrastructure.Persistence.DbContextScopeSource(db);
        var visible = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking(), Erp.Hrm.Application.Generated.EmploymentAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var named = await visible.Where(e => people.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Take(PayReadinessQueries.ListLimit)
            .Select(e => new ReadinessEmployee(e.Id, e.EmployeeNo)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ReadinessOutcome(ReadinessStatus.Failed, waiting.Sum(w => w.CancelsInputId is null ? w.Items.Count : 1), named);
    }
}
