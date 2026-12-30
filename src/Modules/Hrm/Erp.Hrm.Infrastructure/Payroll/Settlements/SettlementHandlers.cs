using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Separations;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// The end of a settlement's approval (document type <c>hrm.final_settlement</c>, slice S1.43 Build item 5; FR-XM-29, FR-XM-32), on the deciding transaction. The kernel refuses
/// the requester and every subject (the leaver, the maker, those who resolved items or added lines). Approved: the open items of the leaver are read again; a blocking item the
/// settlement has not resolved (one that appeared while it waited) refuses the approval; otherwise the settlement is approved (the database also wants its clearance cleared or
/// waived) and <c>hrm.settlement.approved</c> is written. Rejected or withdrawn: it is drafted again. Returned: it stays with its requester.
/// </summary>
internal sealed class SettlementApprovalHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public string DocumentType => SettlementEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        var ct = cancellationToken;
        if (outcome.Outcome == WorkflowOutcomes.Returned)
        {
            return;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.final_settlements where id = {outcome.DocumentId} for update", ct).ConfigureAwait(false);
        var row = await db.Set<FinalSettlement>().FirstOrDefaultAsync(s => s.Id == outcome.DocumentId && s.CompanyId == outcome.CompanyId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (row.Status != SettlementStatuses.Submitted || row.WorkflowInstanceId != outcome.InstanceId)
        {
            throw new WorkflowException(SettlementService.NotDrafting);
        }

        var now = clock.UtcNow;
        var by = outcome.DecidedBy;
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            row.Status = SettlementStatuses.Calculated;
            row.WorkflowInstanceId = null;
            row.SubmittedAt = null;
            row.SubmittedBy = null;
            row.ClearanceStatus = "pending";
            EmploymentApplier.Bump(row, now, by);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        // FR-XM-29: nothing new may have opened while the request waited (a task assigned to the leaver, a claim drafted).
        var open = await services.GetRequiredService<ISeparationClearance>().OpenItemsAsync(row.EmploymentId, ct).ConfigureAwait(false);
        var items = await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == row.Id).ToListAsync(ct).ConfigureAwait(false);
        var unresolved = open.Items.Where(i => i.Blocking && !items.Any(k => k.Source == i.Source && k.ItemKey == i.Key && k.Status == "resolved")).Select(i => i.Source + ":" + i.Key).ToList();
        if (unresolved.Count > 0)
        {
            throw new WorkflowException(SettlementRules.ItemsOpen, unresolved);
        }

        // Review S1.43 finding 20: a bond that became active while the request waited stops the approval in words.
        if (await SettlementReadiness.BondMissingAsync(db, row, ct).ConfigureAwait(false))
        {
            throw new WorkflowException(SettlementReadiness.BondMissing);
        }

        // Review S1.43 findings 2, 4 and 5: the run's result must still be what was sent (the same lines both ways, loans unchanged, the same net, not negative).
        var result = await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(r => r.PayRunId == row.PayRunId && r.EmploymentId == row.EmploymentId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException(SettlementReadiness.RunStale);
        if (await SettlementReadiness.CheckAsync(db, row, result, sent: true, ct).ConfigureAwait(false) is { } refused)
        {
            throw new WorkflowException(refused.Key);
        }

        row.Status = SettlementStatuses.Approved;
        row.ApprovedAt = now;
        EmploymentApplier.Bump(row, now, by);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = SettlementEvents.Approved, AggregateType = SettlementEvents.AggregateType, AggregateId = row.Id,
            Payload = System.Text.Json.JsonSerializer.SerializeToDocument(new
            {
                settlementId = row.Id, employmentId = row.EmploymentId, companyId = row.CompanyId, payRunId = row.PayRunId, separationId = row.SeparationId, approvedBy = by,
            }, System.Text.Json.JsonSerializerOptions.Web),
            Headers = System.Text.Json.JsonSerializer.SerializeToDocument(new { actor = by }, System.Text.Json.JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// The end of a write-off's approval (document type <c>hrm.settlement_writeoff</c>, slice S1.43 Build item 2, ruling Q2; FR-XM-29, FR-XM-32). The kernel refuses the asker and the
/// leaver; a second step joins when the amount reaches the threshold setting. Approved: the item is resolved as written off; a loan or advance is closed in the loan ledger by a
/// <c>write_off</c> entry of its outstanding principal and becomes written off (one never paid out is cancelled). Rejected or withdrawn: the item is open again. The settlement must
/// still be drafted to take an approval.
/// </summary>
internal sealed class SettlementWriteOffHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public string DocumentType => SettlementEvents.WriteOffDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        var ct = cancellationToken;
        if (outcome.Outcome == WorkflowOutcomes.Returned)
        {
            return;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var item = await db.Set<FinalSettlementItem>().FirstOrDefaultAsync(i => i.Id == outcome.DocumentId && i.CompanyId == outcome.CompanyId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.final_settlements where id = {item.SettlementId} for update", ct).ConfigureAwait(false);
        var settlement = await db.Set<FinalSettlement>().FirstAsync(s => s.Id == item.SettlementId, ct).ConfigureAwait(false);
        var drafting = SettlementStatuses.Drafting.Contains(settlement.Status);
        if (item.Status != "pending" || item.WorkflowInstanceId != outcome.InstanceId)
        {
            throw new WorkflowException(SettlementService.ItemResolved);
        }

        if (!drafting)
        {
            if (outcome.Outcome == WorkflowOutcomes.Approved)
            {
                throw new WorkflowException(SettlementService.NotDrafting); // a cancelled settlement takes no write-off
            }

            return; // a rejection or withdrawal of a write-off of a settlement no longer drafted changes nothing
        }

        var now = clock.UtcNow;
        var by = outcome.DecidedBy;
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            item.Status = "open";
            item.Resolution = null;
            item.Reason = null;
            item.ResolvedAt = null;
            item.ResolvedBy = null;
            item.WorkflowInstanceId = null;
            EmploymentApplier.Bump(item, now, by);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        // R-3540: a claim is never written off and paid as well. One that was sent or approved since the write-off was asked for stops it; a draft ends with it, so it is not sent later.
        if (item.Source == SettlementService.ExpenseSource && Guid.TryParse(item.ItemKey, out var claimId))
        {
            var claim = (await db.Set<ExpenseClaim>().FromSqlInterpolated($"select * from hrm.expense_claims where id = {claimId} for update").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            if (await SettlementReadiness.ClaimStillOpenAsync(db, claimId, ct).ConfigureAwait(false))
            {
                throw new WorkflowException(SettlementReadiness.ClaimStillPaid);
            }

            if (claim is { Status: "draft" })
            {
                claim.Status = "cancelled";
                EmploymentApplier.Bump(claim, now, by);
            }
        }

        var rest = false;
        if (item.Source == "loans" && Guid.TryParse(item.ItemKey, out var loanId))
        {
            await LoanLedger.LockAsync(db, loanId, ct).ConfigureAwait(false);
            var loan = await db.Set<Loan>().FirstOrDefaultAsync(l => l.Id == loanId, ct).ConfigureAwait(false);
            if (loan is not null)
            {
                var balance = await LoanLedger.BalanceAsync(db, loan.Id, ct).ConfigureAwait(false);
                var date = DateOnly.FromDateTime(now.UtcDateTime);
                if (balance > 0m)
                {
                    db.Add(LoanLedger.Entry(loan, "write_off", -balance, date, SettlementEvents.SourceType, item.Id, null, now, by));
                    loan.Status = "written_off";
                }
                else if (loan.Status == "approved")
                {
                    loan.Status = "cancelled"; // approved but never paid out: nothing to write off, the loan is cancelled
                }

                foreach (var installment in await db.Set<LoanInstallment>().Where(i => i.LoanId == loan.Id && (i.Status == "scheduled" || i.Status == "skipped")).ToListAsync(ct).ConfigureAwait(false))
                {
                    installment.InterestAmount = 0m;
                    installment.Status = "settled_early"; // nothing more is recovered by payroll (the installment states of S1.41 have no "written off"; the ledger entry says why)
                    EmploymentApplier.Bump(installment, now, by);
                }

                EmploymentApplier.Bump(loan, now, by);
                item.Amount = balance;
            }
        }

        // S1.82a (R-2106): what is left of a salary paid early is written off in its ledger.
        if (item.Source == EarlySalary.EarlySalaryCodes.OpenItemSource && Guid.TryParse(item.ItemKey, out var releaseId))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.early_salary_releases where id = {releaseId} for update", ct).ConfigureAwait(false);
            var balance = await EarlySalary.EarlySalaryLedger.BalanceAsync(db, releaseId, ct).ConfigureAwait(false);
            if (balance > (item.Amount ?? 0m))
            {
                // R-2174: the balance can grow again (the month's run was reopened, its result reversed); only the amount that was asked for and shown is approved, and the route was chosen by it.
                throw new WorkflowException(SettlementService.WriteOffGrew);
            }

            if (balance > 0m)
            {
                var today = await ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(settlement.CompanyId, now, ct).ConfigureAwait(false);
                db.Add(EarlySalary.EarlySalaryLedger.Entry(settlement.CompanyId, releaseId, EarlySalary.EarlySalaryCodes.WriteOff, -balance, today, null, null, item.Id, now, by));
            }

            item.Amount = balance;
        }

        if (item.Source == TravelAdvanceOpenItemSource.SourceCode && Guid.TryParse(item.ItemKey, out var tripId))
        {
            // Review S1.75d M3 (R-2132): the ledger closes with the approved write-off and the journal gets the loss; never more than was approved: money paid out since stays open, and so does the item.
            var trip = (await db.Set<TravelRequest>().FromSqlInterpolated($"select * from hrm.travel_requests where id = {tripId} for update").AsNoTracking().ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
            var open = trip is null ? 0m : Math.Min(await Expenses.ExpenseSettlement.OpenAdvanceAsync(db, tripId, ct).ConfigureAwait(false), item.Amount ?? 0m);
            if (open > 0m)
            {
                var today = await new EmploymentApplier(db, services.GetRequiredService<Erp.Kernel.Contracts.Settings.ISettings>(), Policies.PolicyResolver.For(db, services)).TodayAsync(item.CompanyId, now, ct).ConfigureAwait(false);
                Expenses.ExpenseSettlement.AddEntry(db, trip!, "written_off", open, today, item.Id.ToString(), null, now, by);
            }

            item.Amount = open;
            if (trip is not null && await Expenses.ExpenseSettlement.OpenAdvanceAsync(db, tripId, ct).ConfigureAwait(false) - open > 0m)
            {
                rest = true; // re-review N3: money was paid out after the write-off was asked for; it was not part of the decision, so the item is open again for the rest
            }
        }

        if (rest)
        {
            (item.Status, item.Resolution, item.Reason, item.Amount) = ("open", null, null, null);
            (item.ResolvedAt, item.ResolvedBy, item.WorkflowInstanceId) = (null, null, null);
        }
        else
        {
            item.Status = "resolved";
        }

        EmploymentApplier.Bump(item, now, by);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // The settlement's status follows (a blocked one may now be calculated).
        var all = await db.Set<FinalSettlementItem>().AsNoTracking().Where(i => i.SettlementId == settlement.Id).ToListAsync(ct).ConfigureAwait(false);
        var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == settlement.Id).ToListAsync(ct).ConfigureAwait(false);
        var problems = SettlementRules.Problems([.. lines.Select(l => new SettlementLineState(l.Id, l.Kind, l.LineStatus, l.ComponentId, l.Amount))], [.. all.Select(SettlementService.State)],
            settlement.CalculatedAt is not null);
        settlement.Status = settlement.CalculatedAt is null ? SettlementStatuses.Draft : problems.Count == 0 ? SettlementStatuses.Calculated : SettlementStatuses.Blocked;
        EmploymentApplier.Bump(settlement, now, by);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
