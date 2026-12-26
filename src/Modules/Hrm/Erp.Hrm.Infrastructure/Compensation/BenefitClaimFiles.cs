using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Proof files of a benefit claim (slice S1.44a Build item 3; FR-HRM-CMP-05, FR-KRN-DOC-01; owner type <c>hrm.benefit_claims</c>, CR-100 S1.44a detail f). Medical receipts are personal data, so every file is
/// sensitive. The employee the claim is for and the person who submitted it may read it and, while the claim waits for a decision, add or delete files; whoever decides
/// claims and whose data scope covers the employee may read; so may a reader of claims in scope whose role also shows restricted fields of a claim (S1.84a, R-2280: medical bills;
/// the shipped auditor hides them); nobody else, and nothing in another company's scope. The list of files is copied into the claim when it is decided.
/// </summary>
internal sealed class BenefitClaimAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ICallerAccess caller) : IAttachmentOwner, ISensitiveFilesOwner
{
    public string OwnerType => BenefitClaimEvents.OwnerType;

    /// <summary>A proof may show an illness or a family matter, and nobody marks one when uploading: every one is sensitive (S1.84b, R-2295).</summary>
    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var claim = await db.Set<BenefitClaim>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == ownerId, cancellationToken).ConfigureAwait(false);
        var enrolment = claim is null ? null : await db.Set<BenefitEnrollment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == claim.EnrollmentId, cancellationToken).ConfigureAwait(false);
        if (claim is null || enrolment is null)
        {
            return null;
        }

        var source = new DbContextScopeSource(db);
        var inScope = await scope.AllowsAsync(enrolment, BenefitEnrollmentAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var reader = inScope && await permissions.HasPermissionAsync(CompensationPermissions.ClaimsRead, cancellationToken).ConfigureAwait(false)
            && (await caller.CoversCompanyAsync(CompensationPermissions.ClaimsDecide, claim.CompanyId, cancellationToken).ConfigureAwait(false) // as the decision asks it (review S1.84 M1, O1)
                || await RecordFileRules.ShownAsync(fields, RecordFileRules.BenefitClaims, BenefitEnrollmentAccess.Scope, "read", enrolment, cancellationToken).ConfigureAwait(false));
        var employee = await db.Set<Employment>().AsNoTracking().Where(x => x.Id == enrolment.EmploymentId).Select(x => x.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var party = employee == actor.UserId || claim.CreatedBy == actor.UserId;
        return new AttachmentOwnerAccess(claim.CompanyId, party || reader, party && claim.Status == "submitted", party || reader);
    }
}
