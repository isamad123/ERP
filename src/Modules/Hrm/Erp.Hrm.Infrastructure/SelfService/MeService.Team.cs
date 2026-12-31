using System.Text.Json;
using Erp.Hrm.Infrastructure.Employments;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The manager portal (slice S1.26b, FR-HRM-SSP-02, GHR-09, FR-XM-32): the people the caller manages (the data scope of the caller's role decides who, never the caller's own record),
/// their calendar, and requests made for them. A request made for someone else records the signed-in manager as the acting user (<c>created_by</c> and the audit entry), always waits for
/// a decision (a change the person could make directly is not applied at once on their behalf) and names the manager as a subject of the approval, so the manager never decides it.
/// </summary>
internal sealed partial class MeService
{
    private const int MaxPage = 100;
    private const int CalendarDays = 62;

    private async Task<(Employment? Employment, PeopleResult? Failure)> TeamMemberAsync(Guid employmentId, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var visible = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, permission, Source, ct).ConfigureAwait(false);
        var row = await visible.FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (row is null)
        {
            return (null, PeopleResult.NotFound); // outside the data scope looks like nothing there
        }

        if (await OwnEmployment.IsAsync(db, row, actor.UserId, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden(TeamErrors.OwnRecord)); // one's own record goes through "my requests"
        }

        return CurrentStatuses.Contains(row.Status) ? (row, null) : (null, PeopleResult.Conflict(TeamErrors.PersonNotCurrent));
    }

    private async Task<IQueryable<Employment>> TeamQueryAsync(CancellationToken ct)
    {
        var own = Access.OwnRows.OfPerson(db, actor.UserId);
        var visible = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, SelfServicePermissions.TeamRead, Source, ct).ConfigureAwait(false);
        return visible.Where(e => CurrentStatuses.Contains(e.Status) && !own.Any(o => o.Id == e.Id));
    }

    public async Task<PeopleResult> MembersAsync(string? search, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.TeamRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPage);
        var named = await TeamPeople.NamedAsync(db, scope, permissions, cancellationToken).ConfigureAwait(false);
        var query = (await TeamQueryAsync(cancellationToken).ConfigureAwait(false))
            .Join(db.Set<Person>().AsNoTracking(), e => e.PersonId, p => p.Id, (e, p) => new { E = e, P = p, Named = named.Any(n => n.Id == p.Id) });
        if (!string.IsNullOrWhiteSpace(search))
        {
            var like = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(search.Trim());
            query = query.Where(x => EF.Functions.ILike(x.E.EmployeeNo, like) || (x.Named && (EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(x.P.FirstName), like) || EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(x.P.LastName ?? string.Empty), like))));
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(x => x.E.EmployeeNo).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = rows.Select(x => x.E.Id).ToList();
        var probation = await db.Set<ProbationRecord>().AsNoTracking().Where(p => ids.Contains(p.EmploymentId) && (p.Status == "in_progress" || p.Status == "extended"))
            .Select(p => new { p.EmploymentId, End = p.ExtendedTo ?? p.EndDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            page,
            pageSize,
            total,
            items = rows.Select(x => new
            {
                employmentId = x.E.Id,
                employeeNo = x.E.EmployeeNo,
                name = x.Named ? string.Join(' ', new[] { x.P.FirstName, x.P.LastName }.Where(s => !string.IsNullOrEmpty(s))) : null,
                nameLocal = x.Named ? x.P.NameLocal : null,
                companyId = x.E.CompanyId,
                status = x.E.Status,
                employeeType = x.E.EmployeeType,
                joiningDate = x.E.JoiningDate,
                expectedEndDate = x.E.ExpectedEndDate,
                probationEnd = probation.Where(p => p.EmploymentId == x.E.Id).Select(p => (DateOnly?)p.End).FirstOrDefault(),
            }),
        });
    }

    public async Task<PeopleResult> CalendarAsync(DateOnly? firstDay, DateOnly? lastDay, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.TeamRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && CurrentStatuses.Contains(e.Status)).OrderByDescending(e => e.IsPrimary).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var first = firstDay ?? (own is null ? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime) : await TodayAsync(own.CompanyId, cancellationToken).ConfigureAwait(false));
        var last = lastDay ?? first.AddDays(30);
        if (last < first)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = ["errors.hrm.team.dates_order"] });
        }

        if (last.DayNumber - first.DayNumber > CalendarDays)
        {
            last = first.AddDays(CalendarDays);
        }

        var team = await (await TeamQueryAsync(cancellationToken).ConfigureAwait(false)).Select(e => new { e.Id, e.EmployeeNo, e.CompanyId, e.ExpectedEndDate, e.PersonId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = team.Select(t => t.Id).ToList();
        var named = await TeamPeople.NamedAsync(db, scope, permissions, cancellationToken).ConfigureAwait(false);
        var personIds = team.Select(t => t.PersonId).Distinct().ToList();
        var nameOf = await named.Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => string.Join(' ', new[] { p.FirstName, p.LastName }.Where(s => !string.IsNullOrEmpty(s))), cancellationToken).ConfigureAwait(false);
        string? Name(Guid employmentId) => team.FirstOrDefault(t => t.Id == employmentId) is { } m && nameOf.TryGetValue(m.PersonId, out var n) ? n : null;
        var events = new List<object>();

        foreach (var companyId in team.Select(t => t.CompanyId).Distinct())
        {
            var calendar = await holidays.CalendarOfAsync(companyId, null, cancellationToken).ConfigureAwait(false);
            if (calendar is { } cal)
            {
                foreach (var h in await holidays.HolidaysAsync(cal, first, last, cancellationToken).ConfigureAwait(false))
                {
                    events.Add(new { kind = "holiday", date = h.Date, companyId, holidayName = h.Name, tentative = h.IsTentative });
                }
            }
        }

        var leave = await db.Set<LeaveRequestDay>().AsNoTracking()
            .Where(d => ids.Contains(d.EmploymentId) && d.RequestStatus == "approved" && d.DayKind == "leave" && d.LeaveDate >= first && d.LeaveDate <= last)
            .OrderBy(d => d.LeaveDate).Take(2000).Select(d => new { d.EmploymentId, d.LeaveDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var d in leave)
        {
            var member = team.First(t => t.Id == d.EmploymentId);
            events.Add(new { kind = "leave", date = d.LeaveDate, employmentId = d.EmploymentId, employeeNo = member.EmployeeNo, name = Name(d.EmploymentId) });
        }

        foreach (var m in team.Where(t => t.ExpectedEndDate is { } end && end >= first && end <= last))
        {
            events.Add(new { kind = "contract_end", date = m.ExpectedEndDate, employmentId = m.Id, employeeNo = m.EmployeeNo, name = Name(m.Id) });
        }

        var probation = await db.Set<ProbationRecord>().AsNoTracking().Where(p => ids.Contains(p.EmploymentId) && (p.Status == "in_progress" || p.Status == "extended"))
            .Select(p => new { p.EmploymentId, End = p.ExtendedTo ?? p.EndDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var p in probation.Where(p => p.End >= first && p.End <= last))
        {
            var member = team.First(t => t.Id == p.EmploymentId);
            events.Add(new { kind = "probation_end", date = p.End, employmentId = p.EmploymentId, employeeNo = member.EmployeeNo, name = Name(p.EmploymentId) });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { from = first, to = last, people = team.Count, events });
    }

    public async Task<PeopleResult> RulesAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await TeamMemberAsync(employmentId, SelfServicePermissions.TeamRequest, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var modes = await ModesAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var catalogue = PeopleCatalogue.Default;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            // On behalf every open kind waits for a decision: the screen shows "approval" for all of them.
            kinds = ChangeKinds.All.Select(k => new { kind = k, mode = modes[k] == ChangeModes.NotAllowed ? ChangeModes.NotAllowed : ChangeModes.Approval }),
            contactKinds = PersonService.SelfContactKinds,
            addressKinds = PersonService.AddressKinds,
            relations = catalogue.Relations,
            maritalStatuses = catalogue.MaritalStatuses,
        });
    }

    public async Task<PeopleResult> TeamServiceKindsAsync(CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(SelfServicePermissions.TeamRequest, cancellationToken).ConfigureAwait(false) ? await ServiceKindsAsync(cancellationToken).ConfigureAwait(false) : PeopleResult.Forbidden();

    public async Task<PeopleResult> RequestChangeAsync(Guid employmentId, TeamChangeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (employment, failure) = await TeamMemberAsync(employmentId, SelfServicePermissions.TeamRequest, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        return await CreateChangeAsync(employment, input.Kind, input.EntityId, input.Proposed, onBehalf: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RequestServiceAsync(Guid employmentId, TeamServiceInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (employment, failure) = await TeamMemberAsync(employmentId, SelfServicePermissions.TeamRequest, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var item = (await options.ItemsAsync(SelfServiceNames.ServiceKindsList, activeOnly: true, cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Code == input.Kind);
        if (item is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [input.Kind is null ? ChangeApplier.Required : SelfServiceErrors.ServiceKindUnknown] });
        }

        var note = input.Note?.Trim();
        if (note is { Length: > NoteLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [ChangeApplier.TooLong] });
        }

        var now = clock.UtcNow;
        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        try
        {
            // A letter kind made for somebody else does not make the letter itself (the letter service writes the letter of the signed-in person): HR drafts it from the queue.
            var row = new ServiceRequest
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = employment.CompanyId,
                RequestNo = await numbers.AssignOnCreateAsync(new NumberRequest(SelfServiceNames.NumberType, employment.CompanyId, null, today), cancellationToken).ConfigureAwait(false),
                EmploymentId = employment.Id,
                Kind = item.Code,
                Details = JsonSerializer.SerializeToDocument(new { note, language = input.Language, letterType = LetterTypeOf(item.Attributes), onBehalf = true }, JsonSerializerOptions.Web),
                Status = "submitted",
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, requestNo = row.RequestNo, kind = row.Kind, status = row.Status, actedBy = actor.UserId, rowVersion = row.RowVersion });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refused(pg);
        }
    }

    public async Task<PeopleResult> RequestsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.TeamRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var teamIds = await (await TeamQueryAsync(cancellationToken).ConfigureAwait(false)).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var changes = await db.Set<ChangeRequest>().AsNoTracking().Where(c => teamIds.Contains(c.EmploymentId)).OrderByDescending(c => c.CreatedAt).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        var services = await db.Set<ServiceRequest>().AsNoTracking().Where(s => teamIds.Contains(s.EmploymentId)).OrderByDescending(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => teamIds.Contains(e.Id)).Select(e => new { e.Id, e.EmployeeNo, e.UserRef }).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        bool OnBehalf(Guid employmentId, Guid? createdBy) => employments.TryGetValue(employmentId, out var e) && createdBy is { } c && c != e.UserRef;
        var items = changes.Select(c => new { id = c.Id, type = "change", kind = c.EntityType, status = c.Status, employmentId = c.EmploymentId, employeeNo = employments[c.EmploymentId].EmployeeNo, createdAt = c.CreatedAt, actedBy = OnBehalf(c.EmploymentId, c.CreatedBy) ? c.CreatedBy : (Guid?)null, requestNo = (string?)null })
            .Concat(services.Select(s => new { id = s.Id, type = "service", kind = s.Kind, status = s.Status, employmentId = s.EmploymentId, employeeNo = employments[s.EmploymentId].EmployeeNo, createdAt = s.CreatedAt, actedBy = OnBehalf(s.EmploymentId, s.CreatedBy) ? s.CreatedBy : (Guid?)null, requestNo = (string?)s.RequestNo }))
            .OrderByDescending(x => x.createdAt).Take(100).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }
}
