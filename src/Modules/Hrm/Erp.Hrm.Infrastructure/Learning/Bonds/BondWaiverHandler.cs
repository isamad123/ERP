using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Bonds;

/// <summary>
/// The end of the approval of a bond waiver (document type <c>hrm.bond_waiver</c>, slice S1.50b item 7; FR-HRM-LND-06, FR-XM-32: the kernel never lets the requester or the
/// employee decide), on the deciding transaction. Approved: the bond is waived (who and when are kept) and recovers nothing; refused when the leaver's settlement has already been
/// sent (it is cancelled and drafted again first, so no approved amount is ever stale). Rejected, returned, withdrawn or cancelled: the bond stays active and may be asked about again.
/// </summary>
internal sealed class BondWaiverHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public string DocumentType => BondWaiverFlow.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        var ct = cancellationToken;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.training_bonds where id = {outcome.DocumentId} for update", ct).ConfigureAwait(false);
        var row = await db.Set<TrainingBond>().FirstOrDefaultAsync(b => b.Id == outcome.DocumentId && b.CompanyId == outcome.CompanyId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (row.WaiverInstanceId != outcome.InstanceId || row.Status != BondRules.Active)
        {
            return; // an older or already ended request: nothing left to decide
        }

        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            string[] inPlay = [SettlementStatuses.Submitted, SettlementStatuses.Approved, SettlementStatuses.Paid];
            if (await db.Set<FinalSettlement>().AsNoTracking().AnyAsync(s => s.EmploymentId == row.EmploymentId && inPlay.Contains(s.Status), ct).ConfigureAwait(false))
            {
                throw new WorkflowException(BondRules.InSettlement);
            }

            row.Status = BondRules.Waived;
            row.WaivedBy = outcome.DecidedBy;
            row.WaivedAt = now;
        }
        else if (outcome.Outcome == WorkflowOutcomes.Returned)
        {
            return; // stays with its requester
        }

        row.WaiverInstanceId = null;
        EmploymentApplier.Bump(row, now, outcome.DecidedBy);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
