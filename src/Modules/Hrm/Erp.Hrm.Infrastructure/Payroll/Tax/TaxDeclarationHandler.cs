using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// The end of a declaration's verification request (document type <c>hrm.tax_declaration</c>, slice S1.36b Build item 8; FR-XM-32: the kernel never lets the employee
/// decide), on the deciding transaction. Approved: refused while a line is still pending (the verifier decides every line first), else the declaration is verified.
/// Rejected: its pending lines are rejected with the comment as the reason and the declaration is rejected. Returned or withdrawn: back to draft (pending lines stay
/// pending; decided lines keep counting). A refusal is a <see cref="WorkflowException"/>, so the decision is rolled back and the approver sees why.
/// </summary>
internal sealed class TaxDeclarationHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public string DocumentType => TaxNames.DeclarationDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        var ct = cancellationToken;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var declaration = await db.Set<TaxDeclaration>().FirstOrDefaultAsync(d => d.Id == outcome.DocumentId && d.CompanyId == outcome.CompanyId, ct).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, declaration.Status == TaxDeclarationRules.Submitted, false, TaxDeclarationRules.NotWaiting))
        {
            return;
        }

        var now = clock.UtcNow;
        var pending = await db.Set<TaxDeclarationLine>().Where(l => l.DeclarationId == declaration.Id && l.Status == TaxDeclarationRules.Pending).ToListAsync(ct).ConfigureAwait(false);
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                if (pending.Count > 0)
                {
                    throw new WorkflowException(TaxDeclarationRules.LinesPending);
                }

                declaration.Status = TaxDeclarationRules.Verified;
                declaration.DecidedAt = now;
                break;
            case WorkflowOutcomes.Rejected:
                var reason = string.IsNullOrWhiteSpace(outcome.Comment) ? null : outcome.Comment.Trim()[..Math.Min(outcome.Comment.Trim().Length, TaxDeclarationRules.ReasonLength)];
                foreach (var line in pending)
                {
                    line.Status = TaxDeclarationRules.Rejected;
                    line.DecisionReason = reason;
                    line.DecidedBy = outcome.DecidedBy;
                    line.DecidedAt = now;
                    EmploymentApplier.Bump(line, now, outcome.DecidedBy);
                }

                declaration.Status = TaxDeclarationRules.Rejected;
                declaration.RejectReason = reason;
                declaration.DecidedAt = now;
                break;
            default: // returned, cancelled (withdrawn)
                declaration.Status = TaxDeclarationRules.Draft;
                break;
        }

        EmploymentApplier.Bump(declaration, now, outcome.DecidedBy);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Proof files of a declaration (owner type <c>hrm.tax_declarations</c>, owner id the declaration): the declarant reads them and adds files while the declaration is not
/// waiting for verification; a reader of declarations in scope reads them when they verify declarations of that company or their role shows personal fields of one (S1.84a, R-2280; sensitive: every download
/// is in the access log). Nobody else.
/// </summary>
internal sealed class TaxDeclarationFileOwner(Infrastructure.Generated.HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ICallerAccess caller) : IAttachmentOwner
{
    public string OwnerType => TaxNames.DeclarationOwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var d = await db.Set<TaxDeclaration>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (d is null)
        {
            return null;
        }

        var own = await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == d.EmploymentId && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false)
            && await permissions.HasPermissionAsync(TaxPermissions.Declare, cancellationToken).ConfigureAwait(false);
        var reader = !own && await permissions.HasPermissionAsync(TaxPermissions.DeclarationsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(d, Application.Generated.TaxDeclarationAccess.Scope, "read", new BuildingBlocks.Infrastructure.Persistence.DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && (await caller.CoversCompanyAsync(TaxPermissions.Verify, d.CompanyId, cancellationToken).ConfigureAwait(false) // as the decision asks it (review S1.84 M1)
                || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.TaxDeclarations, Application.Generated.TaxDeclarationAccess.Scope, "read", d, cancellationToken).ConfigureAwait(false));
        var canRead = own || reader;
        return new AttachmentOwnerAccess(d.CompanyId, canRead, own && d.Status != TaxDeclarationRules.Submitted, canRead);
    }
}
