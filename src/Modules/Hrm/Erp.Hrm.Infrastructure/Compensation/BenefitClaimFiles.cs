using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Proof files of a benefit claim (slice S1.44a Build item 3; FR-HRM-CMP-05, FR-KRN-DOC-01; owner type <c>hrm.benefit_claims</c>, CR-100 S1.44a detail f). Medical receipts are personal data, so every file is
/// sensitive. The employee the claim is for and the person who submitted it may read it and, while the claim waits for a decision, add or delete files; readers of claims whose data scope
/// covers the employee (HR's company) may read; nobody else, and nothing in another company's scope. The list of files is copied into the claim when it is decided.
/// </summary>
internal sealed class BenefitClaimAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope) : IAttachmentOwner
{
    public string OwnerType => BenefitClaimEvents.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var claim = await db.Set<BenefitClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var reader = await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var employee = await db.Set<Employment>().AsNoTracking().Where(x => x.Id == enrolment.EmploymentId).Select(x => x.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var party = employee == actor.UserId || claim.CreatedBy == actor.UserId;
        return new AttachmentOwnerAccess(claim.CompanyId, party || reader, party && claim.Status == "submitted", party || reader);
    }
}
