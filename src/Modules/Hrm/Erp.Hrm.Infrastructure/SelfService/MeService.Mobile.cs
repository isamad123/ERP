using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

internal sealed partial class MeService
{
    /// <summary>
    /// What the phone's profile adds to <see cref="ProfileAsync"/> in one answer (slice S1.68c, R-1110; FR-HRM-MOB-60, MUX-09): the job as of today with the unit, branch, location and
    /// manager named, the person's qualifications and skills, and the profile photo with the mode a new one follows. Own employment only; salary is never part of it.
    /// </summary>
    public async Task<PeopleResult> ProfileSummaryAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var person = await db.Set<Person>().AsNoTracking().FirstAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);
        var job = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        object? jobView = null;
        if (job is not null)
        {
            var unit = await NamedAsync(OrgRecordKind.OrgUnit, job.OrgUnitId, cancellationToken).ConfigureAwait(false);
            var branch = await NamedAsync(OrgRecordKind.Branch, job.BranchId, cancellationToken).ConfigureAwait(false);
            var location = job.LocationId is { } loc ? await NamedAsync(OrgRecordKind.Location, loc, cancellationToken).ConfigureAwait(false) : null;
            var position = job.PositionId is { } pid ? await db.Set<Position>().AsNoTracking().Where(p => p.Id == pid).Select(p => new { p.PositionCode, p.Title }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) : null;
            var grade = job.GradeId is { } gid ? await db.Set<Grade>().AsNoTracking().Where(g => g.Id == gid).Select(g => new { g.Code, g.NameI18n }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) : null;
            var manager = job.ManagerEmploymentId is { } mid
                ? await db.Set<Employment>().AsNoTracking().Where(e => e.Id == mid).Join(db.Set<Person>().AsNoTracking(), e => e.PersonId, p => p.Id, (e, p) => new { e.Id, e.EmployeeNo, p.FirstName, p.LastName }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                : null;
            jobView = new
            {
                title = job.Title,
                validFrom = job.ValidFrom,
                isActing = job.IsActing,
                position = position is null ? null : new { code = position.PositionCode, title = position.Title },
                grade = grade is null ? null : new { code = grade.Code, name = grade.NameI18n.RootElement.Clone() },
                orgUnit = unit is null ? null : new { code = unit.Code, name = unit.Name },
                branch = branch is null ? null : new { code = branch.Code, name = branch.Name },
                location = location is null ? null : new { code = location.Code, name = location.Name },
                manager = manager is null ? null : new { employmentId = manager.Id, employeeNo = manager.EmployeeNo, name = string.Join(' ', new[] { manager.FirstName, manager.LastName }.Where(s => !string.IsNullOrEmpty(s))) },
            };
        }

        var qualifications = await db.Set<PersonQualification>().AsNoTracking().Where(q => q.PersonId == person.Id && !q.IsDeleted)
            .OrderBy(q => q.Kind).ThenByDescending(q => q.StartDate).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        var photoMode = await PhotoModeAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var photoWaiting = await db.Set<ChangeRequest>().AnyAsync(c => c.EmploymentId == employment.Id && c.EntityType == Erp.Hrm.Application.SelfService.ChangeKinds.Photo && OpenChange.Contains(c.Status), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            job = jobView,
            qualifications = qualifications.Select(q => new { id = q.Id, kind = q.Kind, title = q.Title, institution = q.Institution, startDate = q.StartDate, endDate = q.EndDate, expiryDate = q.ExpiryDate, gradeOrLevel = q.GradeOrLevel }),
            photo = new { fileId = person.PhotoFileId, mode = photoMode, waiting = photoWaiting, personId = person.Id },
            mobile = new
            {
                documentsCacheAllowed = (await settings.GetAsync(HrmSettingKeys.HrmMobileDocumentsCacheAllowed, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True,
                downloadAllowedTypes = Strings((await settings.GetAsync(HrmSettingKeys.HrmMobileDownloadAllowedTypes, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value),
                bankRevealSeconds = SecondsOf((await settings.GetAsync(HrmSettingKeys.HrmMobileBankRevealSeconds, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value),
            },
        });
    }

    private static int SecondsOf(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 15;

    private static List<string> Strings(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Select(v => v.GetString()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!)] : [];

    private async Task<OrgRecord?> NamedAsync(OrgRecordKind kind, Guid id, CancellationToken ct)
    {
        var found = await org.FindAsync(kind, [id], ct).ConfigureAwait(false);
        return found.Count > 0 ? found[0] : null;
    }
}
