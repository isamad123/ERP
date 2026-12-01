using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Erp.Hrm.Infrastructure.Learning.Training;

internal sealed partial class TrainingService
{
    /// <summary>One certification: the latest uncorrected record of a person and course that carries an expiry date, with its state on the company's date.</summary>
    private sealed record Certification(LearningRecord Record, string State, int DaysLeft, DateOnly Today);

    /// <summary>The days before expiry that count a certification as expiring: the largest reminder lead of the company's setting (0 when none is set).</summary>
    private async Task<int> ExpiringWindowAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmLndCertificationReminderDays, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        var list = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!) : [];
        var leads = TrainingRules.Leads(list);
        return leads.Count == 0 ? 0 : leads.Max();
    }

    /// <summary>
    /// The certifications of people the caller may read (learning records in scope), of current employments. A newer record of the same course replaces an older one, whether
    /// or not it has an expiry (a renewal with no expiry ends the tracking); a corrected record is replaced by its correction.
    /// </summary>
    private async Task<List<Certification>> CertificationListAsync(string? state, Guid? unitId, IReadOnlyCollection<Guid>? employments, int? withinDays, CancellationToken ct)
    {
        var records = await scope.ApplyAsync(db.Set<LearningRecord>().AsNoTracking(), LearningRecordAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        records = records.Where(r => !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id)
            && db.Set<Employment>().Any(e => e.Id == r.EmploymentId && CurrentStatuses.Contains(e.Status))
            && db.Set<LearningRecord>().Any(x => x.EmploymentId == r.EmploymentId && x.CourseId == r.CourseId && x.ExpiresOn != null) );
        if (employments is not null)
        {
            records = records.Where(r => employments.Contains(r.EmploymentId));
        }

        var all = await records.ToListAsync(ct).ConfigureAwait(false);
        var latest = all.GroupBy(r => (r.EmploymentId, Course: r.CourseId ?? r.Id)).Select(g => g.OrderByDescending(r => r.CompletedOn).ThenByDescending(r => r.Id).First()).Where(r => r.ExpiresOn != null).ToList();
        var windows = new Dictionary<Guid, int>();
        var todays = new Dictionary<Guid, DateOnly>();
        var list = new List<Certification>();
        var now = clock.UtcNow;
        foreach (var r in latest)
        {
            if (!windows.TryGetValue(r.CompanyId, out var window))
            {
                windows[r.CompanyId] = window = await ExpiringWindowAsync(r.CompanyId, ct).ConfigureAwait(false);
                todays[r.CompanyId] = await applier.TodayAsync(r.CompanyId, now, ct).ConfigureAwait(false);
            }

            var today = todays[r.CompanyId];
            var cert = new Certification(r, TrainingRules.CertificationState(r.ExpiresOn!.Value, today, window), r.ExpiresOn.Value.DayNumber - today.DayNumber, today);
            if ((string.IsNullOrWhiteSpace(state) || cert.State == state) && (withinDays is not { } w || cert.DaysLeft <= w))
            {
                list.Add(cert);
            }
        }

        if (unitId is { } uid)
        {
            var employmentRows = await db.Set<Employment>().AsNoTracking().Where(e => list.Select(c => c.Record.EmploymentId).Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
            var units = await UnitsAsync([.. employmentRows.Select(e => (e.Id, e.CompanyId))], ct).ConfigureAwait(false);
            list = [.. list.Where(c => units.GetValueOrDefault(c.Record.EmploymentId) == uid)];
        }

        return [.. list.OrderBy(c => c.Record.ExpiresOn).ThenBy(c => c.Record.Id)];
    }

    private async Task<object> CertificationRowsAsync(List<Certification> list, CancellationToken ct)
    {
        var people = await PeopleAsync(list.Select(c => c.Record.EmploymentId).Distinct().ToList(), ct).ConfigureAwait(false);
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => list.Select(c => c.Record.EmploymentId).Contains(e.Id)).Select(e => new { e.Id, e.CompanyId }).ToListAsync(ct).ConfigureAwait(false);
        var units = await UnitsAsync([.. employments.Select(e => (e.Id, e.CompanyId))], ct).ConfigureAwait(false);
        var unitNames = await UnitNamesAsync(units.Values, ct).ConfigureAwait(false);
        var courseIds = list.Where(c => c.Record.CourseId != null).Select(c => c.Record.CourseId!.Value).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var openSessions = await db.Set<CourseSession>().AsNoTracking().Where(s => courseIds.Contains(s.CourseId) && s.Status == "open" && s.StartAt > now).GroupBy(s => s.CourseId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct).ConfigureAwait(false);
        return new
        {
            total = list.Count,
            certifications = list.Select(c =>
            {
                var r = c.Record;
                var course = r.CourseId is { } id ? courses.GetValueOrDefault(id) : null;
                var unit = units.GetValueOrDefault(r.EmploymentId);
                return new
                {
                    recordId = r.Id,
                    employmentId = r.EmploymentId,
                    employeeNo = people.GetValueOrDefault(r.EmploymentId)?.No,
                    name = people.GetValueOrDefault(r.EmploymentId)?.Name,
                    unitId = unit,
                    unitName = unit is { } u ? unitNames.GetValueOrDefault(u) : null,
                    title = r.Title,
                    courseId = r.CourseId,
                    courseCode = course?.Code,
                    completedOn = r.CompletedOn,
                    expiresOn = r.ExpiresOn,
                    daysLeft = c.DaysLeft,
                    state = c.State,
                    certificateFileId = r.CertificateFileId,
                    renewal = r.CourseId is { } cid ? new { courseId = cid, openSessions = openSessions.GetValueOrDefault(cid) } : null,
                };
            }).ToList(),
        };
    }

    public async Task<PeopleResult> CertificationsAsync(string? state, Guid? unitId, Guid? employmentId, int? limit, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var list = await CertificationListAsync(state, unitId, employmentId is { } e ? [e] : null, null, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(limit ?? 200, 1, MostRows);
        var body = await CertificationRowsAsync([.. list.Take(take)], cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: body);
    }

    public async Task<PeopleResult> MyCertificationsAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LearningPermissions.ReadRecords, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var persons = await OwnAsync(employmentId, e => scope.AllowsAsync(new LearningRecord { CompanyId = e.CompanyId, EmploymentId = e.Id }, LearningRecordAccess.Scope, "read", Source, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (persons is null)
        {
            return PeopleResult.NotFound;
        }

        var own = persons.Select(x => x.Id).ToList();
        var list = await CertificationListAsync(null, null, own, null, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await CertificationRowsAsync(list, cancellationToken).ConfigureAwait(false));
    }
}
