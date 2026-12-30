using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The end of the approval of an offer (document type <c>hrm.offer</c>, slice S1.66 Build item 16; FR-HRM-REC-10, FR-XM-32), on the deciding transaction. Approved: status approved
/// (the recruiter then sends it). Rejected: rejected, for good (a new version starts again). Returned: back to draft, keeping the request. Withdrawn or cancelled: back to draft without
/// a request. The creator, hiring manager and recruiter never decide (the kernel excludes them as the requester and subjects). Nor does anybody who applied for the vacancy themselves, or a delegate of theirs, nor cancel it as an administrator (R-3959): they
/// are asked here and not named as subjects, who would hear what became of the offer; an administrator hands such a task to somebody else.
/// </summary>
internal sealed class OfferHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler, IWorkflowApprovalCheck
{
    public const string NotPending = "errors.hrm.offer.not_pending";

    public string DocumentType => RecruitmentNames.OfferDocumentType;

    public Task CheckApprovalAsync(Guid documentId, Guid companyId, CancellationToken cancellationToken) => CheckApprovalAsync(documentId, companyId, null, cancellationToken);

    public async Task CheckApprovalAsync(Guid documentId, Guid companyId, Guid? actingFor, CancellationToken cancellationToken) =>
        await RefuseApplicantsAsync(services.GetRequiredService<HrmDbContext>(), documentId, actor.UserId, actingFor, cancellationToken).ConfigureAwait(false);

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var row = await db.Set<Offer>().FirstOrDefaultAsync(o => o.Id == outcome.DocumentId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        // Whoever sent the offer may always withdraw it, and a request that was sent back always ends (R-3123); every other end is somebody's decision.
        if (outcome.Outcome != WorkflowOutcomes.Cancelled || !(outcome.WasReturned || outcome.DecidedBy == row.SubmittedBy))
        {
            await RefuseApplicantsAsync(db, outcome.DocumentId, outcome.DecidedBy, outcome.ActingFor, cancellationToken).ConfigureAwait(false);
        }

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

    private static async Task RefuseApplicantsAsync(HrmDbContext db, Guid offerId, Guid by, Guid? actingFor, CancellationToken ct)
    {
        var posting = await (from o in db.Set<Offer>().AsNoTracking() join a in db.Set<Domain.Generated.Application>().AsNoTracking() on o.ApplicationId equals a.Id where o.Id == offerId select a.PostingId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (await OwnApplications.OnPostingAsync(db, posting, by, ct).ConfigureAwait(false)
            || (actingFor is { } other && await OwnApplications.OnPostingAsync(db, posting, other, ct).ConfigureAwait(false)))
        {
            throw new WorkflowException(RecruitmentErrors.OwnPosting);
        }
    }
}
