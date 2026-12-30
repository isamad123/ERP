using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The profile photo's file owner (slice S1.68c, R-1111; FR-HRM-MOB-63; owner type <c>hrm.person_photos</c>, the id is the person). Only the person adds a photo (their
/// own employment, found from the token), and only while they have a current employment, or somebody who may change that person and the photo field (gap part G3, B11: HR adds one); the person and the people who may read persons within their data scope and whose role shows the photo (S1.84a, R-2280: class personal) may read it.
/// A camera writes the place of the shot into a photograph, so the metadata is removed before the file is stored (<see cref="IImageMetadataStrippingOwner"/>). The photo is
/// shown on the profile only after HR approved it (or at once when the tenant does not require approval): a file here is a candidate, the person's own record names the one in use.
/// </summary>
internal sealed class PersonPhotoAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields) : IAttachmentOwner, IImageMetadataStrippingOwner
{
    private static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    public string OwnerType => PersonPhotoNames.OwnerType;

    public bool StripsImageMetadata => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == ownerId && !p.IsDeleted, cancellationToken).ConfigureAwait(false);
        if (person is null)
        {
            return null;
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.PersonId == ownerId && e.UserRef == actor.UserId && Current.Contains(e.Status)).Select(e => e.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var reader = own == Guid.Empty
            && await permissions.HasPermissionAsync("hrm.persons.read", cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(person, PersonAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && await RecordFileRules.ShownAsync(fields, RecordFileRules.PersonPhotos, PersonAccess.Scope, "read", person, cancellationToken).ConfigureAwait(false);
        var company = own != Guid.Empty ? own : await db.Set<Employment>().AsNoTracking().Where(e => e.PersonId == ownerId).OrderByDescending(e => e.IsPrimary).Select(e => e.CompanyId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var keeper = own == Guid.Empty && await MayChangeAsync(person, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(company, own != Guid.Empty || reader, own != Guid.Empty || keeper, false);
    }

    /// <summary>The right to change this person, asked for the record (R-2288), and the photo field open to that role.</summary>
    private async Task<bool> MayChangeAsync(Person person, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        if (!await scope.AllowsActionAsync(person, PersonAccess.Scope, Erp.Hrm.Contracts.People.PeoplePermissions.PersonsUpdate, source, ct).ConfigureAwait(false))
        {
            return false;
        }

        var plan = await fields.PlanAsync(PersonAccess.Fields, PersonAccess.Scope, "update", source, ct).ConfigureAwait(false);
        return (await plan.ResolveAsync([person], source, ct).ConfigureAwait(false))[0].CanEdit("photo_file_id");
    }

}
