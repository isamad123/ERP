using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The end of the approval of an offer (document type <c>hrm.offer</c>, slice S1.66 Build item 16; FR-HRM-REC-10, FR-XM-32), on the deciding transaction. Approved: status approved
/// (the recruiter then sends it). Rejected: rejected, for good (a new version starts again). Returned: back to draft, keeping the request. Withdrawn or cancelled: back to draft without
/// a request. The creator, hiring manager and recruiter never decide (the kernel excludes them as the requester and subjects).
/// </summary>
internal sealed class OfferHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public const string NotPending = "errors.hrm.offer.not_pending";

    public string DocumentType => RecruitmentNames.OfferDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var row = await db.Set<Offer>().FirstOrDefaultAsync(o => o.Id == outcome.DocumentId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == OfferCodes.Pending, row.Status == OfferCodes.Draft && row.WorkflowInstanceId == outcome.InstanceId, NotPending))
        {
            return;
        }

        var now = clock.UtcNow;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                row.Status = OfferCodes.Approved;
                row.DecidedAt = outcome.DecidedAt;
                row.DecidedBy = outcome.DecidedBy;
                break;
            case WorkflowOutcomes.Rejected:
                row.Status = OfferCodes.Rejected;
                row.DecidedAt = outcome.DecidedAt;
                row.DecidedBy = outcome.DecidedBy;
                row.EndReason = outcome.Comment;
                break;
            case WorkflowOutcomes.Returned:
                row.Status = OfferCodes.Draft;
                break;
            default:
                row.Status = OfferCodes.Draft;
                row.WorkflowInstanceId = null;
                break;
        }

        EmploymentApplier.Bump(row, now, outcome.DecidedBy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
