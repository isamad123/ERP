using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// Loan changes (slice S1.75c item 6; FR-HRM-LON-04, FR-XM-32). <b>The employee's request</b>: for their own active loan, to skip the next installments, spread the rest over a new count,
/// or settle the rest through payroll; what a type offers and how much is its loan policy (no default: unset means not offered). The request waits on document type <c>hrm.loan_change</c>
/// (the line manager, then finance; the employee never approves) and <see cref="LoanChangeHandler"/> applies it in the deciding transaction. One request is open per loan.
/// <b>HR's adjustment</b>: hold an installment (payroll leaves it; the balance still counts it), release it, or move it to another open pay period of the loan's pay group, always with a
/// reason, written to <c>hrm.loan_adjustments</c> and the change log; never on a loan of one's own and never on an installment a calculated run holds.
/// </summary>
internal sealed class LoanChangeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IWorkflowService workflow,
    LoanFacts facts,
    EmploymentApplier applier) : ILoanChangeService
{
    public const string NotFound = "errors.data.not_found";
    public const string ReasonRequired = "errors.hrm.loan.change.reason_required";
    public const string ReasonLong = "errors.hrm.loan.reason_long";
    public const string KindUnknown = "errors.hrm.loan.change.kind_unknown";
    public const string ActionUnknown = "errors.hrm.loan.change.action_unknown";
    public const string PeriodRequired = "errors.hrm.loan.change.period_required";
    public const string PeriodNotFree = "errors.hrm.loan.change.period_not_free";
    public const string NotAdjustable = "errors.hrm.loan.change.not_adjustable";
    private const int ReasonLength = 500;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> RequestAsync(LoanChangeRequestBody request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(LoanPermissions.ChangeRequest, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        if (reason.Length > ReasonLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonLong] });
        }

        if (request.Kind is null || !LoanChangeKinds.All.Contains(request.Kind, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [KindUnknown] });
        }

        if (request.LoanId is not { } loanId)
        {
            return PeopleResult.NotFound;
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await LoanLedger.LockAsync(db, loanId, cancellationToken).ConfigureAwait(false);
                var loan = await db.Set<Loan>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == loanId, cancellationToken).ConfigureAwait(false);
                var employment = loan is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == loan.EmploymentId, cancellationToken).ConfigureAwait(false);
                if (loan is null || employment is null || employment.UserRef != actor.UserId)
                {
                    result = PeopleResult.NotFound; // only the borrower asks; anybody else gets the same answer as for a loan that does not exist
                    return;
                }

                if (loan.Status != "active")
                {
                    result = PeopleResult.Conflict(LoanService.NotActive);
                    return;
                }

                var now = clock.UtcNow;
                var today = await applier.TodayAsync(loan.CompanyId, now, cancellationToken).ConfigureAwait(false);
                var type = await db.Set<LoanType>().AsNoTracking().FirstAsync(t => t.Id == loan.LoanTypeId, cancellationToken).ConfigureAwait(false);
                var rules = await facts.RulesAsync(type, today, cancellationToken).ConfigureAwait(false);
                if (rules is null)
                {
                    result = PeopleResult.Conflict(LoanChangeRules.NotOffered);
                    return;
                }

                var skippedBefore = await db.Set<LoanChangeRequest>().AsNoTracking().Where(r => r.LoanId == loan.Id && r.Kind == LoanChangeKinds.Skip && r.Status == "applied").SumAsync(r => (int?)r.SkipCount, cancellationToken).ConfigureAwait(false) ?? 0;
                if (LoanChangeRules.Offered(rules, request.Kind, request.SkipCount, skippedBefore, request.NewInstallments) is { } problem)
                {
                    result = PeopleResult.Conflict(problem);
                    return;
                }

                if (await db.Set<LoanChangeRequest>().AsNoTracking().AnyAsync(r => r.LoanId == loan.Id && r.Status == "requested", cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.Conflict(LoanChangeRules.Pending);
                    return;
                }

                var row = new LoanChangeRequest
                {
                    Id = Guid.CreateVersion7(now), CompanyId = loan.CompanyId, LoanId = loan.Id, EmploymentId = employment.Id, Kind = request.Kind,
                    SkipCount = request.Kind == LoanChangeKinds.Skip ? request.SkipCount : null,
                    NewInstallments = request.Kind == LoanChangeKinds.Restructure ? request.NewInstallments : null,
                    Reason = reason, Status = "requested", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                db.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = Json(loan.CompanyId.ToString()),
                    ["employee_no"] = Json(employment.EmployeeNo),
                    ["loan_no"] = Json(loan.LoanNo),
                    ["kind"] = Json(request.Kind),
                    ["employee"] = Json(actor.UserId.ToString()),
                };
                if (await LeaveWorkflowValues.LineManagerAsync(db, employment.Id, today, cancellationToken).ConfigureAwait(false) is { } manager)
                {
                    values["line_manager"] = Json(manager.ToString());
                }

                var started = await workflow.StartAsync(new WorkflowStartRequest(LoanEvents.ChangeDocumentType, row.Id, loan.CompanyId, [actor.UserId], values), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                row.WorkflowInstanceId = started.InstanceId;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, loanId = loan.Id, kind = row.Kind, status = row.Status, instanceId = started.InstanceId });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> AdjustAsync(Guid loanId, Guid installmentId, LoanInstallmentAdjustBody request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(LoanPermissions.InstallmentsAdjust, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        if (reason.Length > ReasonLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonLong] });
        }

        if (request.Action is not ("hold" or "release" or "move"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["action"] = [ActionUnknown] });
        }

        if (request.Action == "move" && request.PayPeriodId is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["payPeriodId"] = [PeriodRequired] });
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await LoanLedger.LockAsync(db, loanId, cancellationToken).ConfigureAwait(false);
                var loan = await db.Set<Loan>().FirstOrDefaultAsync(l => l.Id == loanId, cancellationToken).ConfigureAwait(false);
                if (loan is null || !await scope.AllowsActionAsync(loan, LoanAccess.Scope, LoanPermissions.InstallmentsAdjust, Source, cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.NotFound;
                    return;
                }

                var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == loan.EmploymentId, cancellationToken).ConfigureAwait(false);
                if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.Forbidden(LoanService.OwnLoan);
                    return;
                }

                var installment = await db.Set<LoanInstallment>().FirstOrDefaultAsync(i => i.Id == installmentId && i.LoanId == loan.Id, cancellationToken).ConfigureAwait(false);
                if (installment is null)
                {
                    result = PeopleResult.NotFound;
                    return;
                }

                if (loan.Status != "active")
                {
                    result = PeopleResult.Conflict(LoanService.NotActive);
                    return;
                }

                if (installment.PayResultLineId is not null)
                {
                    result = PeopleResult.Conflict(LoanChangeRules.RunOpen);
                    return;
                }

                var now = clock.UtcNow;
                var from = installment.PayPeriodId;
                Guid? to = null;
                switch (request.Action)
                {
                    case "hold" when installment.Status is "scheduled" or "skipped":
                        installment.Status = "held";
                        break;
                    case "release" when installment.Status == "held":
                        installment.Status = "scheduled";
                        break;
                    case "move" when installment.Status is "scheduled" or "skipped" or "held":
                        var target = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == request.PayPeriodId, cancellationToken).ConfigureAwait(false);
                        var group = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == from).Select(p => p.PayGroupId).FirstAsync(cancellationToken).ConfigureAwait(false);
                        if (target is null || target.PayGroupId != group || target.Status is not ("future" or "open")
                            || await db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == target.Id && r.Kind != Erp.Hrm.Contracts.Payroll.PayRunKinds.EarlySalary && r.Status != "cancelled", cancellationToken).ConfigureAwait(false))
                        {
                            result = PeopleResult.Conflict(PeriodNotFree);
                            return;
                        }

                        installment.PayPeriodId = target.Id;
                        to = target.Id;
                        break;
                    default:
                        result = PeopleResult.Conflict(NotAdjustable);
                        return;
                }

                EmploymentApplier.Bump(installment, now, actor.UserId);
                db.Add(new LoanAdjustment
                {
                    Id = Guid.CreateVersion7(now), CompanyId = loan.CompanyId, LoanId = loan.Id, InstallmentId = installment.Id, Action = request.Action, FromPeriodId = from, ToPeriodId = to,
                    Reason = reason, CreatedAt = now, CreatedBy = actor.UserId,
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Done, Body: new { loanId = loan.Id, installmentId = installment.Id, status = installment.Status, payPeriodId = installment.PayPeriodId, action = request.Action });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    private static JsonElement Json<T>(T value) => JsonSerializer.SerializeToElement(value);
}
