using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.LoanTransfer;

/// <summary>
/// Moves the loans of a transfer when they may move (slice S1.75b, R-2067): consumer of <c>hrm.employee_separated</c> with a next employment, and of <c>hrm.pay_run.finalized</c>
/// for the people of the run who moved to another company, in the dispatcher's transaction. What cannot move is left for HR's list and tried again by the daily job
/// <see cref="LoanTransferJob"/>.
/// </summary>
public sealed class LoanTransferConsumer(IServiceProvider services, IClock clock) : IEventConsumer
{
    public string Name => "hrm.loan_transfer";

    public bool Accepts(string eventType) => eventType is EmploymentEvents.EmployeeSeparated or PayRunEvents.Finalized;

    public async Task HandleAsync(OutboxEvent message, DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(transaction);
        var p = message.Payload;
        var actor = message.Headers.ValueKind == JsonValueKind.Object && message.Headers.TryGetProperty("actor", out var a) && a.ValueKind == JsonValueKind.String && Guid.TryParse(a.GetString(), out var g) ? g : Guid.Empty;
        List<Guid> people;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        if (message.EventType == EmploymentEvents.EmployeeSeparated)
        {
            if (!p.TryGetProperty("nextEmploymentId", out var n) || n.ValueKind != JsonValueKind.String)
            {
                return; // not a transfer between companies
            }

            people = [p.GetProperty("employmentId").GetGuid()];
        }
        else
        {
            var run = p.GetProperty("pay_run_id").GetGuid();
            people = await LoanTransfers.Movers(db).Where(x => db.Set<PayRunEmployee>().Any(e => e.PayRunId == run && e.EmploymentId == x.Id)).OrderBy(x => x.Id).Select(x => x.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var id in people)
        {
            // Review L5: each person stands alone; a move that fails is left for the daily pass and named on the list.
            await LoanTransferFollower.FollowAsync(db, services, id, clock.UtcNow, actor, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// HR's view of the loans of a transfer and the push (R-2067, R-2068): both employments in the caller's scope, amounts only with the salary class, nobody moves loans of their own.
/// </summary>
internal sealed class LoanTransferService(HrmDbContext db, IServiceProvider services, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ISensitiveAccessLog accessLog) : ILoanTransferService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> GetAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LoanPermissions.LoansRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (transfer, refusal) = await FindAsync(employmentId, "read", cancellationToken).ConfigureAwait(false);
        return refusal ?? new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(transfer!.Value, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> MoveAsync(Guid employmentId, LoanTransferInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LoanPermissions.Transfer, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (transfer, refusal) = await FindAsync(employmentId, "transfer", cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var (from, to, separation) = transfer!.Value;
        if (await OwnEmployment.AnyAsync(db, [from.Id, to.Id], actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(LoanTransferRules.OwnLoan);
        }

        var chosen = new Dictionary<Guid, Guid>();
        foreach (var map in input.Maps ?? [])
        {
            if (map.LoanId is not { } loan || map.ToLoanTypeId is not { } type || !chosen.TryAdd(loan, type))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["maps"] = [LoanTransferRules.TypeInvalid] });
            }
        }

        try
        {
            return await MoveAsync((from, to, separation), chosen, cancellationToken).ConfigureAwait(false);
        }
        catch (NumberingException ex)
        {
            return PeopleResult.Conflict(ex.ErrorKey); // R-2331: no number for the new loan (a gap-free counter somebody holds): nothing moved, and the person is told to try again
        }
    }

    private async Task<PeopleResult> MoveAsync((Employment From, Employment To, EmploymentEvent Separation) transfer, Dictionary<Guid, Guid> chosen, CancellationToken cancellationToken)
    {
        var (from, to, separation) = transfer;
        PeopleResult result = PeopleResult.NotFound;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (chosen.Count > 0)
            {
                // A type is chosen only for a loan that waits for one, among the second company's types of the same kind.
                var before = await LoanTransfers.PlanAsync(db, services, from, to, separation, null, cancellationToken).ConfigureAwait(false);
                var with = await LoanTransfers.PlanAsync(db, services, from, to, separation, chosen, cancellationToken).ConfigureAwait(false);
                if (chosen.Keys.Any(id => before.All(i => i.Loan.Id != id || i.State != LoanTransferStates.NeedsType)))
                {
                    result = PeopleResult.Conflict(LoanTransferRules.NotMappable);
                    return;
                }

                if (with.Any(i => chosen.ContainsKey(i.Loan.Id) && i.Target is null))
                {
                    result = PeopleResult.Fields(new Dictionary<string, string[]> { ["maps"] = [LoanTransferRules.TypeInvalid] });
                    return;
                }
            }

            var moved = await LoanTransfers.MoveDueAsync(db, services, from.Id, chosen, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
            await LoanTransferFollower.RecordAsync(db, services, from.Id, failed: false, tell: false, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false); // the person sees it here
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            var view = await ViewAsync((from, to, separation), cancellationToken).ConfigureAwait(false);
            view["moved"] = moved;
            result = new PeopleResult(PeopleOutcome.Done, Body: view);
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<Dictionary<string, object?>> ViewAsync((Employment From, Employment To, EmploymentEvent Separation) t, CancellationToken ct)
    {
        var items = await LoanTransfers.PlanAsync(db, services, t.From, t.To, t.Separation, null, ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(LoanAccess.Fields, LoanAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = await plan.ResolveAsync([.. items.Select(i => i.Loan)], Source, ct).ConfigureAwait(false);
        var types = await db.Set<LoanType>().AsNoTracking().Where(x => x.CompanyId == t.To.CompanyId && x.IsActive && !x.IsDeleted).OrderBy(x => x.Code)
            .Select(x => new { id = x.Id, code = x.Code, kind = x.Kind }).ToListAsync(ct).ConfigureAwait(false);
        var shown = access.Count(a => a.Of("principal") >= FieldAccessLevel.ReadOnly);
        if (shown > 0)
        {
            await accessLog.RecordAsync("hrm.loans", null, ["principal"], "view", shown, ct).ConfigureAwait(false); // review L2 (GHR-06)
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["fromEmploymentId"] = t.From.Id,
            ["toEmploymentId"] = t.To.Id,
            ["fromCompanyId"] = t.From.CompanyId,
            ["toCompanyId"] = t.To.CompanyId,
            ["firstDay"] = t.Separation.EffectiveDate,
            ["choice"] = TransferApplier.CarryOver(t.Separation)?.Loans ?? "carry",
            ["items"] = items.Select((i, n) => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["loanId"] = i.Loan.Id, ["loanNo"] = i.Loan.LoanNo, ["typeCode"] = i.Type.Code, ["kind"] = i.Type.Kind, ["currencyCode"] = i.Loan.CurrencyCode, ["state"] = i.State,
                ["installmentsLeft"] = i.Installments, ["balance"] = access[n].Of("principal") >= FieldAccessLevel.ReadOnly ? i.Balance : null,
                ["hasGuarantor"] = i.Loan.GuarantorEmploymentId is not null, ["movedToLoanId"] = i.MovedToId, ["movedToLoanNo"] = i.MovedToNo,
            }).ToList(),
            ["types"] = types,
        };
    }

    /// <summary>The transfer the employment is part of, when the caller's scope covers both sides; otherwise not found.</summary>
    private async Task<((Employment From, Employment To, EmploymentEvent Separation)? Transfer, PeopleResult? Refusal)> FindAsync(Guid employmentId, string action, CancellationToken ct)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == employmentId, ct).ConfigureAwait(false);
        if (e is null || !await AllowedAsync(e, action, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (await LoanTransfers.FindAsync(db, employmentId, ct).ConfigureAwait(false) is not { } found)
        {
            return (null, PeopleResult.Conflict(LoanTransferRules.NoTransfer));
        }

        return await AllowedAsync(found.From, action, ct).ConfigureAwait(false) && await AllowedAsync(found.To, action, ct).ConfigureAwait(false) ? (found, null) : (null, PeopleResult.NotFound);
    }

    private async Task<bool> AllowedAsync(Employment e, string action, CancellationToken ct) =>
        await scope.AllowsAsync(new Loan { CompanyId = e.CompanyId, EmploymentId = e.Id, LoanNo = string.Empty, CurrencyCode = string.Empty }, LoanAccess.Scope, action, Source, ct).ConfigureAwait(false);
}
