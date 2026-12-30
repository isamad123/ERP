using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Reports;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Text.Json;

namespace Erp.Hrm.Infrastructure.SelfService;

internal sealed partial class MeService
{
    private const int BirthdayDays = 30;
    private const int BirthdayLimit = 100;

    /// <summary>
    /// Colleagues' birthdays of the next 30 days (G14, R-3695; FR-HRM-SSP-02; ruling R-378): one's own team (the same line manager, one's manager, one's direct reports) and one's own unit,
    /// by name, day and month, never the year. A company switches it off with <c>hrm.ssp.birthdays_enabled</c>. The caller is found from the token; nothing is asked about anybody else.
    /// </summary>
    public async Task<PeopleResult> BirthdaysAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var on = (await settings.GetAsync(SelfServiceNames.BirthdaysSetting, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        if (on.ValueKind == JsonValueKind.False)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { enabled = false, from = today, items = Array.Empty<object>() });
        }

        var current = db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today));
        var own = await current.Where(a => a.EmploymentId == employment.Id).OrderByDescending(a => a.ValidFrom).Select(a => new { a.OrgUnitId, a.ManagerEmploymentId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var unit = own?.OrgUnitId;
        var manager = own?.ManagerEmploymentId;
        var self = employment.Id;
        var near = current.Where(a => a.EmploymentId != self && (a.ManagerEmploymentId == self || (manager != null && (a.ManagerEmploymentId == manager || a.EmploymentId == manager)) || (unit != null && a.OrgUnitId == unit)));
        var colleagues = await (from a in near
                                join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                                join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                                where e.CompanyId == employment.CompanyId && CurrentStatuses.Contains(e.Status) && p.DateOfBirth != null && p.Id != employment.PersonId
                                select new { e.Id, p.FirstName, p.LastName, Born = p.DateOfBirth!.Value, Team = a.ManagerEmploymentId == self || (manager != null && (a.ManagerEmploymentId == manager || a.EmploymentId == manager)) })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var last = today.AddDays(BirthdayDays - 1);
        var items = colleagues.DistinctBy(c => c.Id)
            .Select(c => new { Row = c, Next = CelebrationRules.NextOccurrence(c.Born, today) })
            .Where(x => x.Next <= last)
            .OrderBy(x => x.Next).ThenBy(x => x.Row.FirstName, StringComparer.Ordinal).Take(BirthdayLimit)
            .Select(x => new
            {
                employmentId = x.Row.Id,
                name = string.Join(' ', new[] { x.Row.FirstName, x.Row.LastName }.Where(s => !string.IsNullOrEmpty(s))),
                date = x.Next,
                monthDay = x.Row.Born.ToString("MM-dd", CultureInfo.InvariantCulture),
                team = x.Row.Team,
            }).ToList();
        if (items.Count > 0)
        {
            await services.GetRequiredService<ISensitiveAccessLog>().RecordAsync(PersonAccess.Fields.Resource, null, ["date_of_birth"], "view", items.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { enabled = true, from = today, items });
    }

    /// <summary>
    /// How the person's own pages show dates (G14, R-3696; FR-HRM-SSP-08, ruling R-379): their own switch, with the company's correction and calendar for the Hijri date.
    /// </summary>
    public async Task<PeopleResult> DateDisplayAsync(CancellationToken cancellationToken)
    {
        var (employment, _) = await OwnAsync(null, cancellationToken).ConfigureAwait(false);
        var context = new SettingContext(employment?.CompanyId, actor.UserId);
        var on = (await settings.GetAsync(SelfServiceNames.HijriDatesSetting, context, cancellationToken).ConfigureAwait(false)).Value.ValueKind == JsonValueKind.True;
        var offset = (await settings.GetAsync(HrmSettingKeys.HrmAttHijriOffsetDays, context, cancellationToken).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var days) && HijriDates.ValidOffset(days) ? days : 0;
        var method = (await settings.GetAsync(HrmSettingKeys.HrmAttHijriMethod, context, cancellationToken).ConfigureAwait(false)).Value is { ValueKind: JsonValueKind.String } m ? m.GetString() : null;
        return new PeopleResult(PeopleOutcome.Done, Body: new { hijri = on, offsetDays = offset, method = method ?? HijriDates.UmmAlQura });
    }
}
