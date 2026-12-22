using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The employee portal's services (slice S1.26a; FR-HRM-SSP-01, -12, FR-HRM-EMP-08, GHR-09, GHR-12, FR-XM-32). The employment is the one linked to the signed-in user
/// (<c>UserRef</c>): a request's <c>employmentId</c> only picks among the caller's own employments and never reaches another person's. Salary is not part of any answer.
/// A change the settings call direct is applied at once; any other waits for HR through the document type <c>hrm.change_request</c>, where the requester and the subject
/// (the same person) never approve (FR-XM-32). A service request of a kind that maps to a letter type makes the letter request of S1.24; the others wait in HR's queue.
/// </summary>
internal sealed partial class MeService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IWorkflowService workflow,
    INumberAllocator numbers,
    IOptionListReader options,
    ILetterService letters,
    EmploymentApplier applier,
    IHolidayCalendars holidays,
    IOrgStructure org,
    ICurrentClientAction currentAction,
    IClientActions actions,
    IServiceProvider services) : IMeService, ITeamPortal
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private static readonly string[] OpenChange = ["submitted"];
    private static readonly string[] OpenService = ["submitted", "in_progress"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== who I am

    public async Task<PeopleResult> EmploymentsAsync(CancellationToken cancellationToken)
    {
        var user = actor.UserId;
        var rows = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status))
            .OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(e => new { id = e.Id, employeeNo = e.EmployeeNo, companyId = e.CompanyId, status = e.Status, isPrimary = e.IsPrimary }),
        });
    }

    private async Task<(Employment? Employment, PeopleResult? Failure)> OwnAsync(Guid? employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        var query = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status));
        if (employmentId is { } id && id != Guid.Empty)
        {
            query = query.Where(e => e.Id == id);
        }

        var own = await query.OrderByDescending(e => e.IsPrimary).ThenBy(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return own is null ? (null, new PeopleResult(PeopleOutcome.NotFound, SelfServiceErrors.NoEmployment)) : (own, null);
    }

    private async Task<DateOnly> TodayAsync(Guid companyId, CancellationToken ct)
    {
        var zone = await applier.ZoneAsync(companyId, ct).ConfigureAwait(false);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
    }

    // ================================================================== profile and home

    public async Task<PeopleResult> ProfileAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var person = await db.Set<Person>().AsNoTracking().FirstAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var contacts = await db.Set<PersonContact>().AsNoTracking().Where(c => c.PersonId == person.Id).OrderBy(c => c.Kind).ThenByDescending(c => c.IsPrimary).ToListAsync(cancellationToken).ConfigureAwait(false);
        var addresses = await db.Set<PersonAddress>().AsNoTracking().Where(a => a.PersonId == person.Id && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).OrderBy(a => a.Kind).ToListAsync(cancellationToken).ConfigureAwait(false);
        var relations = await db.Set<PersonRelation>().AsNoTracking().Where(r => r.PersonId == person.Id && !r.IsDeleted).OrderBy(r => r.FullName).ToListAsync(cancellationToken).ConfigureAwait(false);
        var identifiers = await db.Set<PersonIdentifier>().AsNoTracking().Where(i => i.PersonId == person.Id).OrderBy(i => i.Kind).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            companyId = employment.CompanyId,
            status = employment.Status,
            employeeType = employment.EmployeeType,
            joiningDate = employment.JoiningDate,
            confirmationDate = employment.ConfirmationDate,
            expectedEndDate = employment.ExpectedEndDate,
            person = new
            {
                id = person.Id,
                personNo = person.PersonNo,
                firstName = person.FirstName,
                middleName = person.MiddleName,
                lastName = person.LastName,
                nameLocal = person.NameLocal,
                gender = person.Gender,
                dateOfBirth = person.DateOfBirth,
                maritalStatus = person.MaritalStatus,
                nationalityCode = person.NationalityCode,
            },
            contacts = contacts.Select(c => new { id = c.Id, kind = c.Kind, value = c.Value, isPrimary = c.IsPrimary }),
            addresses = addresses.Select(a => new { id = a.Id, kind = a.Kind, address = a.Address.RootElement.Clone(), validFrom = a.ValidFrom }),
            relations = relations.Select(r => new { id = r.Id, relation = r.Relation, fullName = r.FullName, phone = r.Phone, dateOfBirth = r.DateOfBirth, isDependent = r.IsDependent, isEmergencyContact = r.IsEmergencyContact }),
            // Identifiers are always masked here: the last digits only; the full value is the HR reveal endpoint's, with its access log (GHR-02).
            identifiers = identifiers.Select(i => new { id = i.Id, kind = i.Kind, countryCode = i.CountryCode, last4 = i.ValueLast4, expiryDate = i.ExpiryDate }),
        });
    }

    public async Task<PeopleResult> HomeAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var openChanges = await db.Set<ChangeRequest>().CountAsync(c => c.EmploymentId == employment.Id && OpenChange.Contains(c.Status), cancellationToken).ConfigureAwait(false);
        var openServices = await db.Set<ServiceRequest>().CountAsync(s => s.EmploymentId == employment.Id && OpenService.Contains(s.Status), cancellationToken).ConfigureAwait(false);
        var person = await db.Set<Person>().AsNoTracking().FirstAsync(p => p.Id == employment.PersonId, cancellationToken).ConfigureAwait(false);

        // A manager sees the contracts of their team that end soon: the employments the data scope of the role lets them read, never the caller's own.
        var horizon = today.AddDays(60);
        var team = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var ending = await team.Where(e => e.Id != employment.Id && CurrentStatuses.Contains(e.Status) && e.ExpectedEndDate != null && e.ExpectedEndDate >= today && e.ExpectedEndDate <= horizon)
            .OrderBy(e => e.ExpectedEndDate).Take(20)
            .Join(db.Set<Person>().AsNoTracking(), e => e.PersonId, p => p.Id, (e, p) => new { e.Id, e.EmployeeNo, e.ExpectedEndDate, p.FirstName, p.LastName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            firstName = person.FirstName,
            today,
            openChangeRequests = openChanges,
            openServiceRequests = openServices,
            ownBirthday = person.DateOfBirth is { } birth ? NextBirthday(birth, today) : (DateOnly?)null,
            ownContractEnd = employment.ExpectedEndDate,
            teamContractEnds = ending.Select(x => new { employmentId = x.Id, employeeNo = x.EmployeeNo, name = string.Join(' ', new[] { x.FirstName, x.LastName }.Where(s => !string.IsNullOrEmpty(s))), date = x.ExpectedEndDate }),
        });
    }

    private static DateOnly NextBirthday(DateOnly birth, DateOnly today)
    {
        DateOnly Of(int year) => birth.Month == 2 && birth.Day == 29 && !DateTime.IsLeapYear(year) ? new DateOnly(year, 2, 28) : new DateOnly(year, birth.Month, birth.Day);
        var thisYear = Of(today.Year);
        return thisYear >= today ? thisYear : Of(today.Year + 1);
    }

    // ================================================================== helpers shared by the request halves

    private async Task<IReadOnlyDictionary<string, string>> ModesAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(SelfServiceNames.ChangeableFieldsSetting, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        var entries = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString()).ToList() : [];
        return SelfServiceRules.Modes(entries);
    }

    private static PeopleResult Refused(PostgresException pg) => PersonService.Refusal(pg);
}
