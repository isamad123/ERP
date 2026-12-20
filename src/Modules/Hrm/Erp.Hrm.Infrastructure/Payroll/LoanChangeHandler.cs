using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// The end of an approval of a loan change request (document type <c>hrm.loan_change</c>, slice S1.75c item 6; FR-HRM-LON-04, FR-XM-32), on the deciding transaction. Approved: the loan is
/// locked, everything is checked again on today's facts (the loan is active, the policy still offers the kind, no calculated run holds an installment, the schedule and the ledger agree), the
/// pure plan of <see cref="LoanChangeRules"/> replaces the open installments (kept as <c>superseded</c>) with new ones of the next schedule version in the next free pay periods, the request
/// becomes <c>applied</c> and Finance gets <c>hrm.loan.schedule_changed</c>; a refusal is the workflow's (the approval is refused and the request stays open). The ledger is not touched:
/// payroll recovers the new installments as it recovers any. Rejected: the request is rejected. Withdrawn or cancelled: the request is withdrawn. Returned: nothing changes.
/// </summary>
internal sealed class LoanChangeHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public const string NotPending = "errors.hrm.loan.change.not_pending";
    public const string LoanNotActive = "errors.hrm.loan.not_active";

    public string DocumentType => LoanEvents.ChangeDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var request = await db.Set<LoanChangeRequest>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        await LoanLedger.LockAsync(db, request.LoanId, cancellationToken).ConfigureAwait(false);
        await db.Entry(request).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (outcome.Outcome == WorkflowOutcomes.Returned)
        {
            return;
        }

        if (request.Status != "requested")
        {
            throw new WorkflowException(NotPending);
        }

        var now = clock.UtcNow;
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            request.Status = outcome.Outcome == WorkflowOutcomes.Rejected ? "rejected" : "withdrawn";
            EmploymentApplier.Bump(request, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var loan = await db.Set<Loan>().FirstAsync(l => l.Id == request.LoanId, cancellationToken).ConfigureAwait(false);
        if (loan.Status != "active")
        {
            throw new WorkflowException(LoanNotActive);
        }

        var applier = ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db);
        var facts = new LoanFacts(db, services.GetRequiredService<ISettings>());
        var today = await applier.TodayAsync(loan.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var type = await db.Set<LoanType>().AsNoTracking().FirstAsync(t => t.Id == loan.LoanTypeId, cancellationToken).ConfigureAwait(false);
        var rules = await facts.RulesAsync(type, today, cancellationToken).ConfigureAwait(false) ?? throw new WorkflowException(LoanChangeRules.NotOffered);
        var skippedBefore = await db.Set<LoanChangeRequest>().AsNoTracking().Where(r => r.LoanId == loan.Id && r.Kind == LoanChangeKinds.Skip && r.Status == "applied").SumAsync(r => (int?)r.SkipCount, cancellationToken).ConfigureAwait(false) ?? 0;
        if (LoanChangeRules.Offered(rules, request.Kind, request.SkipCount, skippedBefore, request.NewInstallments) is { } notOffered)
        {
            throw new WorkflowException(notOffered);
        }

        var all = await db.Set<LoanInstallment>().Where(i => i.LoanId == loan.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var open = all.Where(i => i.Status is "scheduled" or "skipped" or "held").ToList();
        var balance = await LoanLedger.BalanceAsync(db, loan.Id, cancellationToken).ConfigureAwait(false);
        if (open.Sum(i => i.PrincipalAmount) != balance)
        {
            throw new WorkflowException(LoanService.LedgerMismatch);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == loan.EmploymentId, cancellationToken).ConfigureAwait(false);
        var context = await facts.ReadAsync(employment, today, cancellationToken).ConfigureAwait(false);
        if (context.PayGroupId is not { } payGroup)
        {
            throw new WorkflowException(LoanService.NoPayGroup);
        }

        var view = open.Select(i => new OpenInstallment(i.Id, i.Seq, i.PrincipalAmount, i.InterestAmount, i.Status, i.PayResultLineId is not null)).ToList();
        LoanChangePlan plan;
        LoanPeriods periods;
        switch (request.Kind)
        {
            case LoanChangeKinds.Skip:
                plan = LoanChangeRules.Skip(view, request.SkipCount ?? 0);
                var lastEnd = open.Count == 0 ? today : await db.Set<PayPeriod>().AsNoTracking().Where(p => open.Select(i => i.PayPeriodId).Contains(p.Id)).MaxAsync(p => p.EndDate, cancellationToken).ConfigureAwait(false);
                periods = await facts.PeriodsAfterAsync(payGroup, lastEnd, plan.Created.Count, cancellationToken).ConfigureAwait(false);
                break;
            case LoanChangeKinds.Restructure:
                var schedule = LoanSchedule.Build(LoanChangeRules.RemainingPrincipal(view), loan.InterestMethod ?? LoanMethods.None, loan.InterestRate, request.NewInstallments ?? 1, LoanSchedule.PeriodsPerYear(context.Frequency!), context.Decimals, context.Mode);
                plan = LoanChangeRules.Restructure(view, schedule);
                periods = await facts.PeriodsAsync(payGroup, null, today, plan.Created.Count, cancellationToken).ConfigureAwait(false);
                break;
            default:
                plan = LoanChangeRules.Settle(view);
                periods = await facts.PeriodsAsync(payGroup, null, today, plan.Created.Count, cancellationToken).ConfigureAwait(false);
                break;
        }

        if (plan.Problem is { } problem)
        {
            throw new WorkflowException(problem);
        }

        if (!periods.Enough)
        {
            throw new WorkflowException(LoanService.CalendarShort);
        }

        var version = all.Max(i => i.ScheduleVersion) + 1;
        var seq = all.Max(i => i.Seq);
        foreach (var replaced in open.Where(i => plan.Superseded.Contains(i.Id)))
        {
            replaced.Status = "superseded";
            EmploymentApplier.Bump(replaced, now, actor.UserId);
        }

        for (var n = 0; n < plan.Created.Count; n++)
        {
            db.Add(new LoanInstallment
            {
                Id = Guid.CreateVersion7(now), CompanyId = loan.CompanyId, LoanId = loan.Id, Seq = ++seq, PayPeriodId = periods.Periods[n].Id,
                PrincipalAmount = plan.Created[n].Principal, InterestAmount = plan.Created[n].Interest, Status = "scheduled", ScheduleVersion = version, ChangeRequestId = request.Id,
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            });
        }

        request.Status = "applied";
        request.AppliedOn = today;
        request.ScheduleVersion = version;
        EmploymentApplier.Bump(request, now, actor.UserId);
        db.Add(LoanLedger.Event(LoanEvents.ScheduleChanged, loan, new
        {
            loanId = loan.Id, loanNo = loan.LoanNo, companyId = loan.CompanyId, employmentId = loan.EmploymentId, kind = request.Kind, scheduleVersion = version, requestId = request.Id,
            installmentsReplaced = plan.Superseded.Count, installmentsMade = plan.Created.Count,
        }, now, actor.UserId));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
