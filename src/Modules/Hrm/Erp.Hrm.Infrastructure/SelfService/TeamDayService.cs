using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Reports;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The manager's day view (slice S1.69a; FR-HRM-WSP-01, -02, -09, -10, -11). The team is the data scope of the caller's role on employments, without their own record (the same
/// query as <c>/api/hrm/team/members</c>); the day's status of each person is the attendance dashboard's classification, so the totals are the lengths of the lists. Contact values
/// follow the permission, the data scope and the field rule of <c>hrm.person_contacts.value</c> person by person, and each contact shown is access-logged. Task counts wait for the
/// task data of S1.67 and are not part of the answer until it exists.
/// </summary>
internal sealed partial class TeamDayService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    ITeamDayClassifier classifier,
    EmploymentApplier applier) : ITeamDay
{
    private const int MaxPage = 100;
    private const int ContractHorizonDays = 60;
    private const int ProbationHorizonDays = 14;
    private static readonly string[] Current = ["pre_joining", "active", "on_notice"];

    [GeneratedRegex(@"^\+?[0-9 ()\-]{5,24}$")]
    private static partial Regex PhoneShape();

    [GeneratedRegex(@"^[^@\s<>,;""]{1,64}@[^@\s<>,;""]{1,255}$")]
    private static partial Regex EmailShape();

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> TodayAsync(string? status, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.TeamRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (status is { Length: > 0 } && !DashboardStatuses.All.Contains(status, StringComparer.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = ["errors.data.unknown_code"] });
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPage);
        var own = Access.OwnRows.OfPerson(db, actor.UserId);
        var team = (await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking(), EmploymentAccess.Scope, SelfServicePermissions.TeamRead, Source, cancellationToken).ConfigureAwait(false))
            .Where(e => Current.Contains(e.Status) && !own.Any(o => o.Id == e.Id));
        var people = await classifier.ClassifyAsync(team, cancellationToken).ConfigureAwait(false);
        int N(string s) => people.Count(p => p.Status == s);
        var totals = new
        {
            headcount = people.Count,
            scheduled = people.Count(p => p.Status != DashboardStatuses.NotScheduled),
            present = N(DashboardStatuses.Present) + N(DashboardStatuses.Late),
            late = N(DashboardStatuses.Late),
            absent = N(DashboardStatuses.Absent),
            onLeave = N(DashboardStatuses.OnLeave),
            onDuty = N(DashboardStatuses.OnDuty),
            notYetPunched = N(DashboardStatuses.NotYetPunched),
            notDue = N(DashboardStatuses.NotDue),
            notScheduled = N(DashboardStatuses.NotScheduled),
            noPolicy = N(DashboardStatuses.NoPolicy),
        };

        var wanted = status is { Length: > 0 } ? DashboardRules.Expand(status) : null;
        var matching = people.Where(p => wanted is null || wanted.Contains(p.Status, StringComparer.Ordinal)).ToList();
        var ids = matching.Select(m => m.EmploymentId).ToList();
        var rows = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id))
            .Join(db.Set<Person>().AsNoTracking(), e => e.PersonId, p => p.Id, (e, p) => new { e.Id, e.EmployeeNo, e.PersonId, e.ExpectedEndDate, p.FirstName, p.LastName })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var byId = rows.ToDictionary(r => r.Id);
        var ordered = matching.Where(m => byId.ContainsKey(m.EmploymentId)).OrderBy(m => m.Status, StringComparer.Ordinal).ThenBy(m => byId[m.EmploymentId].EmployeeNo, StringComparer.Ordinal).ThenBy(m => m.EmploymentId).ToList();
        var pageRows = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var shown = pageRows.Select(r => byId[r.EmploymentId]).ToList();
        var shownPeople = shown.Select(r => r.PersonId).Distinct().ToList();
        var named = (await (await TeamPeople.NamedAsync(db, scope, permissions, cancellationToken).ConfigureAwait(false)).Where(p => shownPeople.Contains(p.Id)).Select(p => p.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var contacts = await ContactsAsync([.. shown.Select(r => r.PersonId).Distinct()], cancellationToken).ConfigureAwait(false);
        var everyone = people.Select(p => p.EmploymentId).ToList();
        var probation = await db.Set<ProbationRecord>().AsNoTracking().Where(p => everyone.Contains(p.EmploymentId) && (p.Status == "in_progress" || p.Status == "extended"))
            .Select(p => new { p.EmploymentId, End = p.ExtendedTo ?? p.EndDate }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var probationEnd = probation.GroupBy(p => p.EmploymentId).ToDictionary(g => g.Key, g => (DateOnly?)g.Min(x => x.End));

        // Contracts and probations that end soon, judged in each company's own date (the same horizons as the HR workspace).
        var companies = people.Select(p => p.CompanyId).Distinct().ToList();
        var today = new Dictionary<Guid, DateOnly>();
        foreach (var company in companies)
        {
            var zone = await applier.ZoneAsync(company, cancellationToken).ConfigureAwait(false);
            today[company] = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.UtcNow, zone).DateTime);
        }

        var companyOf = people.ToDictionary(p => p.EmploymentId, p => p.CompanyId);
        var ends = await db.Set<Employment>().AsNoTracking().Where(e => everyone.Contains(e.Id) && e.ExpectedEndDate != null).Select(e => new { e.Id, End = e.ExpectedEndDate!.Value }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var probationsSoon = probationEnd.Count(x => x.Value is { } end && companyOf.TryGetValue(x.Key, out var c) && end >= today[c] && end <= today[c].AddDays(ProbationHorizonDays));
        var contractsSoon = ends.Count(x => companyOf.TryGetValue(x.Id, out var c) && x.End >= today[c] && x.End <= today[c].AddDays(ContractHorizonDays));

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            asOf = clock.UtcNow,
            companies = today.Select(t => new { companyId = t.Key, date = t.Value }).OrderBy(t => t.companyId).ToList(),
            totals,
            contractEndsSoon = contractsSoon,
            probationEndsSoon = probationsSoon,
            status,
            page,
            pageSize,
            total = ordered.Count,
            items = pageRows.Select(p =>
            {
                var r = byId[p.EmploymentId];
                var end = probationEnd.GetValueOrDefault(p.EmploymentId);
                return new
                {
                    employmentId = p.EmploymentId,
                    employeeNo = r.EmployeeNo,
                    name = named.Contains(r.PersonId) ? string.Join(' ', new[] { r.FirstName, r.LastName }.Where(s => !string.IsNullOrEmpty(s))) : null,
                    status = p.Status,
                    shiftStart = p.ShiftStart,
                    firstPunch = p.FirstPunch,
                    contractEnd = r.ExpectedEndDate,
                    probationEnd = end,
                    contact = contacts.GetValueOrDefault(r.PersonId),
                };
            }).ToList(),
        });
    }

    /// <summary>
    /// A phone number and a work e-mail for each person, only where the caller may read contacts of that person and the value's field rule shows it unmasked; the value must have the
    /// shape of a number or an address, so a link built from it cannot carry anything else. What is shown is access-logged once for the answer.
    /// </summary>
    private async Task<Dictionary<Guid, TeamContact>> ContactsAsync(IReadOnlyList<Guid> personIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, TeamContact>();
        if (personIds.Count == 0 || !await permissions.HasPermissionAsync("hrm.person_contacts.read", ct).ConfigureAwait(false))
        {
            return result;
        }

        var visible = await scope.ApplyAsync(db.Set<PersonContact>().AsNoTracking(), PersonContactAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var contacts = await visible.Where(c => personIds.Contains(c.PersonId) && (c.Kind == "mobile" || c.Kind == "phone" || c.Kind == "phone_work" || c.Kind == "email_work")).ToListAsync(ct).ConfigureAwait(false);
        if (contacts.Count == 0)
        {
            return result;
        }

        var plan = await fields.PlanAsync(PersonContactAccess.Fields, PersonContactAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(contacts, Source, ct).ConfigureAwait(false);
        var open = new List<PersonContact>();
        for (var i = 0; i < contacts.Count; i++)
        {
            if (maps[i].Of("value") >= FieldAccessLevel.ReadOnly)
            {
                open.Add(contacts[i]);
            }
        }

        foreach (var group in open.GroupBy(c => c.PersonId))
        {
            var phone = group.Where(c => c.Kind is "mobile" or "phone" or "phone_work" && PhoneShape().IsMatch(c.Value)).OrderBy(c => c.Kind == "phone_work" ? 0 : c.Kind == "mobile" ? 1 : 2).ThenByDescending(c => c.IsPrimary).FirstOrDefault();
            var mail = group.Where(c => c.Kind == "email_work" && EmailShape().IsMatch(c.Value)).OrderByDescending(c => c.IsPrimary).FirstOrDefault();
            if (phone is not null || mail is not null)
            {
                result[group.Key] = new TeamContact(phone?.Value, mail?.Value);
            }
        }

        if (result.Count > 0)
        {
            await accessLog.RecordAsync(PersonContactAccess.Fields.Resource, null, ["value"], "view", result.Count, ct).ConfigureAwait(false);
        }

        return result;
    }

    private sealed record TeamContact(string? Phone, string? Email);
}
