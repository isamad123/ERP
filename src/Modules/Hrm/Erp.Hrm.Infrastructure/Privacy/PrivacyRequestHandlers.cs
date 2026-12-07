using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The end of the approval of a privacy request (slice S1.53a; FR-XM-32: the kernel never lets the requester or the person decide), on the deciding transaction.
/// Approved: the request waits to be completed (by a holder of the manage permission, or the nightly job for erasures); rejected: it ends; withdrawn or cancelled:
/// it is cancelled; returned: it stays with its requester. Nothing is erased or exported here: completing works out the plan again first.
/// </summary>
internal abstract class PrivacyRequestHandlerBase(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public abstract string DocumentType { get; }

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        var ct = cancellationToken;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.privacy_requests where id = {outcome.DocumentId} for update", ct).ConfigureAwait(false);
        var row = await db.Set<PrivacyRequest>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (row.WorkflowInstanceId != outcome.InstanceId || row.Status != PrivacyRules.Submitted)
        {
            return; // an older or already ended route: nothing left to decide
        }

        row.Status = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => PrivacyRules.Approved,
            WorkflowOutcomes.Rejected => PrivacyRules.Rejected,
            WorkflowOutcomes.Returned => row.Status,
            _ => PrivacyRules.Cancelled,
        };
        EmploymentApplier.Bump(row, clock.UtcNow, outcome.DecidedBy);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>The access request's route <c>hrm.privacy_request</c>.</summary>
internal sealed class PrivacyAccessHandler(IServiceProvider services, IClock clock) : PrivacyRequestHandlerBase(services, clock)
{
    public override string DocumentType => PrivacyFlows.Access;
}

/// <summary>The erasure's and the retention run's route <c>hrm.erasure_approval</c>.</summary>
internal sealed class PrivacyErasureHandler(IServiceProvider services, IClock clock) : PrivacyRequestHandlerBase(services, clock)
{
    public override string DocumentType => PrivacyFlows.Erasure;
}
