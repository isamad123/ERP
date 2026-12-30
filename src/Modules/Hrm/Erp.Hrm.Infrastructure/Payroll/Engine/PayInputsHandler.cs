using System.Data.Common;
using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>
/// One-time inputs, amounts and units alike, that wait for a payroll manager (G1 line B89; product owner's ruling R-3415; FR-HRM-PAY-07, GHR-06, FR-XM-32): somebody enters, another holder of
/// <c>hrm.pay.change.approve</c> decides, nobody approves their own entry (the kernel) or an input for themselves. The entry is kept sealed; approving runs every check of an entry again and
/// writes the rows under the name of the person who entered them.
/// </summary>
internal sealed class PayInputsHandler(IServiceProvider services, IDataScopeFilter scope, IFieldAccess fields, IFieldEncryptorProvider keys, Erp.BuildingBlocks.Domain.Time.IClock clock, ICurrentActor actor) : IHeldChangeHandler, IHeldUntilClosed
{
    private static readonly string[] AmountField = ["amount"];

    public string Kind => PayHeldChanges.InputsKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public Task<IReadOnlySet<Guid>> ClosedAsync(IReadOnlyCollection<Guid> subjectIds, DbTransaction transaction, CancellationToken cancellationToken) =>
        PayInputsHeld.ClosedAsync(services, subjectIds, transaction, cancellationToken);

    public Task EndedAsync(HeldChange change, Guid subjectId, DbTransaction transaction, CancellationToken cancellationToken) =>
        PayInputsHeld.TellEndedAsync(services, change, subjectId, clock.UtcNow, actor.UserId, transaction, cancellationToken);

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var probes = await ProbesAsync(db, await ReadAsync(change, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (probes.Count == 0)
        {
            return false;
        }

        foreach (var probe in probes)
        {
            if (!await scope.AllowsActionAsync(probe, PayInputAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { Items: { Count: > 0 } items } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);

        // The second person decides on amounts, so they must be able to read them for every one of these people (GHR-06, FR-XM-32).
        if ((await ShownAsync(db, await ProbesAsync(db, plan, ct).ConfigureAwait(false), ct).ConfigureAwait(false)).Contains(false))
        {
            return new HeldChangeProblem(PayHeldChanges.ApproverCannotSee, Forbidden: true);
        }

        var inputs = ActivatorUtilities.CreateInstance<PayInputService>(services, db);
        var (rows, errors) = await inputs.BuildAsync(items, plan.ImportBatchId, change.RequestedBy, ApprovePermission, ct).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            var key = errors.First().Value[0];
            return new HeldChangeProblem(key, Forbidden: key == PayInputService.OwnPay);
        }

        return apply && await inputs.SaveAsync(rows, ct).ConfigureAwait(false) is not null ? new HeldChangeProblem(PayInputService.Duplicate) : null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { Items: { Count: > 0 } items } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var probes = await ProbesAsync(db, plan, cancellationToken).ConfigureAwait(false);
        var shown = await ShownAsync(db, probes, cancellationToken).ConfigureAwait(false);
        var visible = probes.Where((_, n) => shown[n]).Select(p => p.EmploymentId).ToHashSet();
        var ids = probes.Select(p => p.EmploymentId).ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where ids.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToDictionaryAsync(x => x.Id, cancellationToken).ConfigureAwait(false);
        var componentIds = items.Select(i => i.ComponentId).OfType<Guid>().Distinct().ToList();
        var codes = await db.Set<PayComponent>().AsNoTracking().Where(c => componentIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Code, cancellationToken).ConfigureAwait(false);
        var periodId = items[0].PayPeriodId;
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == periodId, cancellationToken).ConfigureAwait(false);
        string Who(Guid id, bool local) => people.TryGetValue(id, out var w) ? $"{w.EmployeeNo} {(local ? w.Person.NameLocal : null) ?? PersonService.DisplayName(w.Person)}" : "–";
        var details = new List<HeldChangeDetail>();
        if (period is not null)
        {
            details.Add(new HeldChangeDetail("hrm.pay.change.detail.period_from", "date", Date: period.StartDate));
            details.Add(new HeldChangeDetail("hrm.pay.change.detail.period_to", "date", Date: period.EndDate));
        }

        details.Add(new HeldChangeDetail("hrm.pay.change.detail.lines", "items", Items:
        [
            .. items.Select(i => $"{Who(i.EmploymentId ?? Guid.Empty, false)} · {codes.GetValueOrDefault(i.ComponentId ?? Guid.Empty, "–")}"
                + (visible.Contains(i.EmploymentId ?? Guid.Empty) ? ": " + Quantity(i.Amount, i.Units) : string.Empty)),
        ]));
        if (visible.Count < probes.Count)
        {
            details.Add(new HeldChangeDetail("hrm.pay.change.detail.lines", "key", Text: PayHeldChanges.AmountHidden));
        }

        var subject = probes.Count == 1
            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = Who(probes[0].EmploymentId, false), ["ur"] = Who(probes[0].EmploymentId, true) }
            : null;
        return new HeldChangeDescription(subject, details, Shown: visible.Count == 0 ? null : [new HeldChangeShown(PayInputAccess.Fields.Resource, probes.Count == 1 ? probes[0].EmploymentId : null, AmountField, visible.Count)]);
    }

    /// <summary>An amount as its digits, units with the sign the page shows for them.</summary>
    internal static string Quantity(decimal? amount, decimal? units) => (amount ?? units ?? 0).ToString("0.####", CultureInfo.InvariantCulture) + (amount is null ? " ×" : string.Empty);

    private async Task<HeldPayInputs?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<HeldPayInputs>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);

    /// <summary>One row for each person of the entry, as the data scopes see it.</summary>
    private static async Task<List<PayInput>> ProbesAsync(HrmDbContext db, HeldPayInputs? plan, CancellationToken ct)
    {
        var ids = (plan?.Items ?? []).Select(i => i.EmploymentId).OfType<Guid>().Distinct().ToList();
        return [.. (await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false))
            .Select(e => new PayInput { CompanyId = e.CompanyId, EmploymentId = e.Id, CurrencyCode = string.Empty, SourceType = string.Empty, Status = "pending" })];
    }

    /// <summary>Whether the reader may see the amount of each of these people, judged person by person (S1.92, R-2656).</summary>
    private Task<List<bool>> ShownAsync(HrmDbContext db, IReadOnlyList<PayInput> probes, CancellationToken ct) => ShownAsync(fields, db, probes, ct);

    internal static async Task<List<bool>> ShownAsync(IFieldAccess fields, HrmDbContext db, IReadOnlyList<PayInput> probes, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var plan = await fields.PlanAsync(PayInputAccess.Fields, PayInputAccess.Scope, "read", source, ct).ConfigureAwait(false);
        return [.. (await plan.ResolveAsync(probes, source, ct).ConfigureAwait(false)).Select(m => FieldAccessLevels.Shows(m.Of("amount")))];
    }
}

/// <summary>
/// The cancellation of a one-time input in force, asked for by somebody who may not approve pay: another person who may decides (R-3415, FR-XM-32). Approving checks again what a cancellation checks
/// (not used by a run, not cancelled, nobody's own pay) and cancels the input; until then the input stands, and no calculation takes it.
/// </summary>
internal sealed class PayInputCancelHandler(IServiceProvider services, IDataScopeFilter scope, IFieldAccess fields, IFieldEncryptorProvider keys, Erp.BuildingBlocks.Domain.Time.IClock clock, ICurrentActor actor) : IHeldChangeHandler, IHeldUntilClosed
{
    private static readonly string[] AmountField = ["amount"];

    public string Kind => PayHeldChanges.InputCancelKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public Task<IReadOnlySet<Guid>> ClosedAsync(IReadOnlyCollection<Guid> subjectIds, DbTransaction transaction, CancellationToken cancellationToken) =>
        PayInputsHeld.ClosedAsync(services, subjectIds, transaction, cancellationToken);

    public Task EndedAsync(HeldChange change, Guid subjectId, DbTransaction transaction, CancellationToken cancellationToken) =>
        PayInputsHeld.TellEndedAsync(services, change, subjectId, clock.UtcNow, actor.UserId, transaction, cancellationToken);

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await RowAsync(db, change, cancellationToken).ConfigureAwait(false) is { } row
            && await scope.AllowsActionAsync(row, PayInputAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (await RowAsync(db, change, ct, forUpdate: apply).ConfigureAwait(false) is not { } row)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        if (!(await PayInputsHandler.ShownAsync(fields, db, [row], ct).ConfigureAwait(false))[0])
        {
            return new HeldChangeProblem(PayHeldChanges.ApproverCannotSee, Forbidden: true);
        }

        var owner = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
        var owners = owner is null ? [] : await OwnEmployment.UsersAsync(db, owner, ct).ConfigureAwait(false);
        if (owners.Contains(actor.UserId) || owners.Contains(change.RequestedBy))
        {
            return new HeldChangeProblem(PayInputService.OwnPay, Forbidden: true);
        }

        if (row.Status != "pending")
        {
            return new HeldChangeProblem(row.Status == "consumed" ? PayInputService.Consumed : PayInputService.Cancelled);
        }

        if (apply)
        {
            row.Status = "cancelled";
            Employments.EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        if (await RowAsync(db, change, cancellationToken).ConfigureAwait(false) is not { } row)
        {
            return new HeldChangeDescription(null, []);
        }

        var shown = (await PayInputsHandler.ShownAsync(fields, db, [row], cancellationToken).ConfigureAwait(false))[0];
        var who = await (from e in db.Set<Employment>().AsNoTracking()
                         join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                         where e.Id == row.EmploymentId
                         select new { e.EmployeeNo, Person = p }).FirstAsync(cancellationToken).ConfigureAwait(false);
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstAsync(p => p.Id == row.PayPeriodId, cancellationToken).ConfigureAwait(false);
        var component = await db.Set<PayComponent>().AsNoTracking().Where(c => c.Id == row.ComponentId).Select(c => c.Code).FirstAsync(cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail>
        {
            new("hrm.pay.change.detail.period_from", "date", Date: period.StartDate),
            new("hrm.pay.change.detail.period_to", "date", Date: period.EndDate),
            new("hrm.pay.change.detail.cancels", "items", Items: [component + (shown ? ": " + PayInputsHandler.Quantity(row.Amount, row.Units) : string.Empty)]),
        };
        if (!shown)
        {
            details.Add(new HeldChangeDetail("hrm.pay.change.detail.lines", "key", Text: PayHeldChanges.AmountHidden));
        }

        return new HeldChangeDescription(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = $"{who.EmployeeNo} {PersonService.DisplayName(who.Person)}", ["ur"] = $"{who.EmployeeNo} {who.Person.NameLocal ?? PersonService.DisplayName(who.Person)}" },
            details, Shown: shown ? [new HeldChangeShown(PayInputAccess.Fields.Resource, row.EmploymentId, AmountField, 1)] : null);
    }

    /// <summary>The input; taken for update when it is about to change, so a decision and a calculation that uses the input never pass each other.</summary>
    private async Task<PayInput?> RowAsync(HrmDbContext db, HeldChange change, CancellationToken ct, bool forUpdate = false)
    {
        if (PayHeldChanges.Open<HeldPayInputCancel>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload) is not { InputId: var id })
        {
            return null;
        }

        return forUpdate
            ? (await db.Set<PayInput>().FromSqlInterpolated($"select * from hrm.pay_inputs where id = {id} for update").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault()
            : await db.Set<PayInput>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == id, ct).ConfigureAwait(false);
    }
}
