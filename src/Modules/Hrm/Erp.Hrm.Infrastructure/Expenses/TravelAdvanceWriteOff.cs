using System.Data.Common;
using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Expenses;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Expenses;

/// <summary>What the second person decides on: the whole rest of one trip's advance as it stood when it was asked for, and why it is given up.</summary>
internal sealed record TravelWriteOffPlan(Guid RequestId, Guid CompanyId, decimal Amount, string Reason);

/// <summary>
/// Giving up what is left of a travel advance (part G29, B133, R-3936; FR-HRM-EXP-04, FR-XM-05, FR-XM-32): asked for with a reason by whoever records the advances of the trip, never by the traveller or whoever made
/// the request, and held for a second person. Nothing is written before that. The rules of the balance stay in the database.
/// </summary>
internal sealed class TravelAdvanceWriteOffService(
    HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IHeldChanges held, IFieldEncryptorProvider keys) : ITravelAdvanceWriteOffs
{
    public async Task<PeopleResult> AskAsync(Guid id, TravelWriteOffInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(TravelPermissions.Settle, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var source = new DbContextScopeSource(db);
        var peek = await db.Set<TravelRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TravelRequestAccess.Scope, "settle", source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await IsPartyAsync(db, peek, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TravelRules.OwnRequest);
        }

        var reason = input.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > TravelRules.PurposeLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? TravelRules.Required : TravelRules.TextTooLong] });
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var request = await HoldAsync(db, id, cancellationToken).ConfigureAwait(false);
                if (request.Status != "approved")
                {
                    result = PeopleResult.Conflict(TravelRules.NotApproved);
                    return;
                }

                var open = await ExpenseSettlement.OpenAdvanceAsync(db, id, cancellationToken).ConfigureAwait(false);
                if (open <= 0m)
                {
                    result = PeopleResult.Conflict(TravelRules.NothingOpen);
                    return;
                }

                if ((await held.PendingAsync(TravelEvents.WriteOffKind, id, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    result = PeopleResult.Conflict(TravelRules.WriteOffWaiting);
                    return;
                }

                var payload = PayHeldChanges.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), new TravelWriteOffPlan(id, request.CompanyId, open, reason));
                var requestId = await held.SubmitAsync(new HeldChangeRequest(TravelEvents.WriteOffKind, TravelRequestAccess.Scope.Resource, id, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    /// <summary>The traveller or whoever made the request: the person, by every account and employment of theirs (X4, R-3892).</summary>
    internal static async Task<bool> IsPartyAsync(HrmDbContext db, TravelRequest request, Guid user, CancellationToken ct) =>
        await OwnEmployment.SameAsync(db, request.CreatedBy, user, ct).ConfigureAwait(false) || await OwnEmployment.IsAsync(db, request.EmploymentId, user, ct).ConfigureAwait(false);

    internal static async Task<TravelRequest> HoldAsync(HrmDbContext db, Guid id, CancellationToken ct) =>
        (await db.Set<TravelRequest>().FromSqlInterpolated($"select * from hrm.travel_requests where id = {id} for update").ToListAsync(ct).ConfigureAwait(false)).Single();
}

/// <summary>The approval of a write-off by a second payroll manager: the rest must still be exactly what was asked for, and the person who decides may see it.</summary>
internal sealed class TravelAdvanceWriteOffHandler(IServiceProvider services, IDataScopeFilter scope, IFieldAccess fields, IFieldEncryptorProvider keys, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    private static readonly string[] AmountField = ["advance_approved"];

    public string Kind => TravelEvents.WriteOffKind;

    public string ApprovePermission => PayPermissions.ChangeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(change, cancellationToken).ConfigureAwait(false) is { } plan
            && await RequestAsync(db, plan, cancellationToken).ConfigureAwait(false) is { } request
            && await scope.AllowsActionAsync(request, TravelRequestAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (await ReadAsync(change, ct).ConfigureAwait(false) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var request = await RequestAsync(db, plan, ct).ConfigureAwait(false);
        if (request is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (await TravelAdvanceWriteOffService.IsPartyAsync(db, request, actor.UserId, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TravelRules.OwnRequest, Forbidden: true);
        }

        if (!await ShownAsync(db, request, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(TravelRules.ApproverCannotSee, Forbidden: true);
        }

        if (apply)
        {
            request = await TravelAdvanceWriteOffService.HoldAsync(db, plan.RequestId, ct).ConfigureAwait(false);
        }

        if (request.Status != "approved")
        {
            return new HeldChangeProblem(TravelRules.NotApproved);
        }

        if (await ExpenseSettlement.OpenAdvanceAsync(db, request.Id, ct).ConfigureAwait(false) != plan.Amount)
        {
            return new HeldChangeProblem(TravelRules.RestChanged); // paid out, given back or used by a claim since: asked again with the new rest
        }

        if (!apply)
        {
            return null;
        }

        var now = clock.UtcNow;
        var today = await ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(request.CompanyId, now, ct).ConfigureAwait(false);
        ExpenseSettlement.AddEntry(db, request, "written_off", plan.Amount, today, plan.Reason, null, now, actor.UserId, journalReference: change.RequestId.ToString());
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        if (await ReadAsync(change, cancellationToken).ConfigureAwait(false) is not { } plan || await RequestAsync(db, plan, cancellationToken).ConfigureAwait(false) is not { } request)
        {
            return new HeldChangeDescription(null, []);
        }

        var shown = await ShownAsync(db, request, cancellationToken).ConfigureAwait(false);
        var no = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == request.EmploymentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var subject = $"{request.RequestNo}, {no}";
        return new HeldChangeDescription(new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = subject, ["ur"] = subject },
        [
            shown ? new HeldChangeDetail("hrm.travel.write_off.detail.amount", "text", Text: plan.Amount.ToString("0.####", CultureInfo.InvariantCulture) + " " + request.CurrencyCode.Trim())
                : new HeldChangeDetail("hrm.travel.write_off.detail.amount", "key", Text: PayHeldChanges.AmountHidden),
            new HeldChangeDetail("hrm.travel.write_off.detail.reason", "text", Text: plan.Reason),
        ], Shown: shown ? [new HeldChangeShown(TravelRequestAccess.Scope.Resource, request.Id, AmountField, 1)] : null);
    }

    private async Task<bool> ShownAsync(HrmDbContext db, TravelRequest request, CancellationToken ct) =>
        (await fields.LevelAsync(TravelRequestAccess.Fields, TravelRequestAccess.Scope, request, AmountField[0], new DbContextScopeSource(db), ct).ConfigureAwait(false)).Shows();

    private static async Task<TravelRequest?> RequestAsync(HrmDbContext db, TravelWriteOffPlan plan, CancellationToken ct) =>
        await db.Set<TravelRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == plan.RequestId && r.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);

    private async Task<TravelWriteOffPlan?> ReadAsync(HeldChange change, CancellationToken ct) =>
        PayHeldChanges.Open<TravelWriteOffPlan>(await keys.GetAsync(ct).ConfigureAwait(false), change.Payload);
}
