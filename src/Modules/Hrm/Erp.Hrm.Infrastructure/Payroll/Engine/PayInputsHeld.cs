using System.Data.Common;
using System.Globalization;
using System.Text.Json;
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

/// <summary>
/// One request of a pay period nobody has decided: lines to enter, or an input to cancel. <paramref name="Ended"/>: it ended by age before anybody decided; of an entry these are then the lines its
/// maker has not entered again.
/// </summary>
internal sealed record WaitingPayInputs(Guid RequestId, Guid RequestedBy, DateTimeOffset? RequestedAt, IReadOnlyList<PayInputLine> Items, Guid? CancelsInputId, bool Ended = false);

/// <summary>
/// What nobody has decided in a pay period (R-3415, R-3612; FR-HRM-PAY-07, -11, -38): the payroll run, its validation, the readiness list and the page of one-time inputs read it here, so
/// an entry or a cancellation that waits for a payroll manager is never forgotten. A request waits as long as the period is open; one that ended all the same stays undecided until the person who asked
/// asks again or takes it back. Read on the kernel's own connection; the services are resolved when used, because the held-change service needs every handler.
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
        var lines = entries.Select(e => new WaitingPayInputs(e.RequestId, e.RequestedBy, e.RequestedAt, PayHeldChanges.Open<HeldPayInputs>(enc, e.Payload)?.Items ?? [], null, e.EndedAt is not null)).ToList();
        var waiting = lines.Where((_, n) => entries[n].Status == Pending).ToList();
        if (entries.Any(e => e.EndedAt is not null))
        {
            waiting.AddRange(await NotAgainAsync(db, payPeriodId, entries, lines, ct).ConfigureAwait(false));
        }

        var inputs = cancels.Select(e => (Change: e, Input: PayHeldChanges.Open<HeldPayInputCancel>(enc, e.Payload)?.InputId)).Where(x => x.Input is not null).ToList();
        var ids = inputs.Select(x => x.Input!.Value).Distinct().ToList();
        // Somebody who approves pay may have cancelled the input meanwhile: then nothing is left to decide for the run.
        var still = ids.Count == 0 ? [] : (await db.Set<PayInput>().AsNoTracking().Where(i => ids.Contains(i.Id) && i.Status != "cancelled").Select(i => i.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        waiting.AddRange(inputs
            .Where(x => still.Contains(x.Input!.Value) && (x.Change.Status == Pending
                || (x.Change.EndedAt is { } ended && !inputs.Exists(l => l.Input == x.Input && l.Change.RequestId != x.Change.RequestId && l.Change.RequestedAt > ended))))
            .Select(x => new WaitingPayInputs(x.Change.RequestId, x.Change.RequestedBy, x.Change.RequestedAt, [], x.Input, x.Change.EndedAt is not null)));
        return waiting;
    }

    private const string Pending = "pending";

    /// <summary>
    /// The lines of entries that ended undecided and that their maker has not entered again since: one later line of the same person and pay part stands for one of them, whatever became of it. What was
    /// approved, or entered while no approval was asked, stands as its input; everything else as its request.
    /// </summary>
    private static async Task<IReadOnlyList<WaitingPayInputs>> NotAgainAsync(HrmDbContext db, Guid payPeriodId, IReadOnlyList<HeldChange> entries, IReadOnlyList<WaitingPayInputs> lines, CancellationToken ct)
    {
        var ended = lines.Select((w, n) => (Entry: w, At: entries[n].EndedAt)).Where(x => x.At is not null).ToList();
        var first = ended.Min(x => x.At!.Value);
        var makers = ended.Select(x => x.Entry.RequestedBy).Distinct().ToList();
        var later = lines.Where((_, n) => entries[n].Status != "approved").SelectMany(w => w.Items.Select(i => (Maker: w.RequestedBy, i.EmploymentId, i.ComponentId, At: w.RequestedAt))).ToList();
        later.AddRange((await db.Set<PayInput>().AsNoTracking().Where(i => i.PayPeriodId == payPeriodId && i.CreatedAt > first && makers.Contains(i.CreatedBy) && Entered.Contains(i.SourceType))
            .Select(i => new { i.CreatedBy, i.EmploymentId, i.ComponentId, i.CreatedAt }).ToListAsync(ct).ConfigureAwait(false))
            .Select(i => (i.CreatedBy, (Guid?)i.EmploymentId, (Guid?)i.ComponentId, (DateTimeOffset?)i.CreatedAt)));
        later.Sort((a, b) => Nullable.Compare(a.At, b.At));
        var open = new List<WaitingPayInputs>();
        foreach (var (entry, at) in ended.OrderBy(x => x.At))
        {
            var left = new List<PayInputLine>();
            foreach (var line in entry.Items)
            {
                var again = later.FindIndex(l => l.Maker == entry.RequestedBy && l.EmploymentId == line.EmploymentId && l.ComponentId == line.ComponentId && l.At > at);
                if (again < 0)
                {
                    left.Add(line);
                }
                else
                {
                    later.RemoveAt(again);
                }
            }

            if (left.Count > 0)
            {
                open.Add(entry with { Items = left });
            }
        }

        return open;
    }

    private static readonly string[] Entered = ["manual", "bonus", "import"];

    /// <summary>The periods that are closed or gone: only there may a request end by age (<see cref="IHeldUntilClosed"/>).</summary>
    public static async Task<IReadOnlySet<Guid>> ClosedAsync(IServiceProvider services, IReadOnlyCollection<Guid> periodIds, DbTransaction transaction, CancellationToken ct)
    {
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var open = await db.Set<PayPeriod>().AsNoTracking().Where(p => periodIds.Contains(p.Id) && p.Status != "closed").Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return periodIds.Except(open).ToHashSet();
    }

    /// <summary>Tells the person who asked that nobody decided before the period was closed: the period and the page, never a name or an amount (GHR-06).</summary>
    public static async Task TellEndedAsync(IServiceProvider services, HeldChange change, Guid periodId, DateTimeOffset now, Guid by, DbTransaction transaction, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == periodId, ct).ConfigureAwait(false) is not { } period)
        {
            return;
        }

        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = PayRunEvents.InputsUndecided, AggregateType = PayEvents.AggregateType, AggregateId = period.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?>
            {
                ["request_id"] = change.RequestId, ["requested_by"] = change.RequestedBy, ["period_from"] = period.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["period_to"] = period.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["company_id"] = period.CompanyId, ["link"] = "/payroll/inputs",
            }),
            Headers = JsonSerializer.SerializeToDocument(new { actor = by }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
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
/// <c>inputs_decided</c> (R-3612; FR-HRM-PAY-38, -07): nothing of the period's one-time inputs waits for a payroll manager or ended undecided. The count is the number of lines and cancellations nobody decided; the
/// employees are named as far as the reader may see them.
/// </summary>
internal sealed class InputsDecidedCheck(HrmDbContext db, IDataScopeFilter scope, IServiceProvider services) : IPayReadinessCheck
{
    public string Code => "inputs_decided";

    public async Task<ReadinessOutcome> CheckAsync(ReadinessContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        // In a closed period nothing is left to decide for a run: what ended there is told to the person who asked, not to payroll.
        var closed = await db.Set<PayPeriod>().AsNoTracking().AnyAsync(p => p.Id == context.PeriodId && p.Status == "closed", cancellationToken).ConfigureAwait(false);
        var waiting = (await PayInputsHeld.OfPeriodAsync(db, services, context.PeriodId, cancellationToken).ConfigureAwait(false)).Where(w => !(closed && w.Ended)).ToList();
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
