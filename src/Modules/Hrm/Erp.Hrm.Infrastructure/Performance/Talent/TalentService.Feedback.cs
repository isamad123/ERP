using System.Text.Json;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Performance;
using Erp.Hrm.Contracts.Performance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Performance.Talent;

internal sealed partial class TalentService
{
    private static readonly string[] Visibilities = ["private", "manager", "shared"];
    private const int MaxAgendaItems = 30;
    private const int MaxAgendaText = 500;

    // ------------------------------------------------------------------ continuous feedback (FR-HRM-PRF-07)

    public async Task<PeopleResult> GiveFeedbackAsync(FeedbackInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.Feedback, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var body = Trimmed(input.Body);
        var kind = Trimmed(input.Kind) ?? "feedback";
        var visibility = Trimmed(input.Visibility) ?? "private";
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.ToEmploymentId is null)
        {
            errors["toEmploymentId"] = ["errors.data.required"];
        }

        if (kind is not ("feedback" or "recognition"))
        {
            errors["kind"] = ["errors.data.invalid_value"];
        }

        if (!Visibilities.Contains(visibility))
        {
            errors["visibility"] = ["errors.data.invalid_value"];
        }

        if (body is null)
        {
            errors["body"] = [TalentRules.TextRequired];
        }
        else if (body.Length > TalentRules.MaxText)
        {
            errors["body"] = [TalentRules.TextTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var to = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.ToEmploymentId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        if (to is null)
        {
            return PeopleResult.NotFound;
        }

        // The giver is the caller's own employment in the receiver's company; a person never gives to themself.
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && e.CompanyId == to.CompanyId && CurrentStatuses.Contains(e.Status))
            .Select(e => new { e.Id, e.PersonId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (mine is null)
        {
            return PeopleResult.NotFound;
        }

        if (mine.PersonId == to.PersonId)
        {
            return PeopleResult.Forbidden(TalentRules.NotYourself);
        }

        var now = clock.UtcNow;
        var row = new FeedbackEntry
        {
            Id = Guid.CreateVersion7(now), CompanyId = to.CompanyId, Kind = kind, FromEmploymentId = mine.Id, ToEmploymentId = to.Id, Body = body!, Visibility = visibility,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { feedbackId = row.Id });
    }

    private async Task<object> FeedbackViewsAsync(IReadOnlyList<FeedbackEntry> rows, CancellationToken ct)
    {
        var people = await PeopleAsync(rows.SelectMany(r => new[] { r.FromEmploymentId, r.ToEmploymentId }).Distinct().ToList(), ct).ConfigureAwait(false);
        return rows.Select(r => new
        {
            id = r.Id, kind = r.Kind, visibility = r.Visibility, body = r.Body, givenAt = r.CreatedAt,
            from = new { employmentId = r.FromEmploymentId, employeeNo = people.GetValueOrDefault(r.FromEmploymentId)?.No, name = people.GetValueOrDefault(r.FromEmploymentId)?.Name },
            to = new { employmentId = r.ToEmploymentId, employeeNo = people.GetValueOrDefault(r.ToEmploymentId)?.No, name = people.GetValueOrDefault(r.ToEmploymentId)?.Name },
        }).ToList();
    }

    public async Task<PeopleResult> MyFeedbackAsync(string? direction, CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.Feedback, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var given = string.Equals(direction, "given", StringComparison.Ordinal);
        var query = db.Set<FeedbackEntry>().AsNoTracking().Where(f => given ? mine.Contains(f.FromEmploymentId) : mine.Contains(f.ToEmploymentId));
        var rows = await query.OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { direction = given ? "given" : "received", items = await FeedbackViewsAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> FeedbackOfAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.FeedbackTeam, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var to = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (to is null || !await scope.AllowsAsync(new FeedbackEntry { CompanyId = to.CompanyId, ToEmploymentId = to.Id }, FeedbackEntryAccess.Scope, "read_team", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // HR (who holds the cycle management permission) reads what was shared and every recognition; a line manager reads what the giver let the manager see.
        var hr = await Has(PerformancePermissions.ManageCycles, cancellationToken).ConfigureAwait(false);
        var all = await db.Set<FeedbackEntry>().AsNoTracking().Where(f => f.ToEmploymentId == employmentId).OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var visible = all.Where(f => TalentRules.MayRead(f.Visibility, f.Kind, mine.Contains(f.FromEmploymentId), mine.Contains(f.ToEmploymentId), !hr, hr)).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentId, items = await FeedbackViewsAsync(visible, cancellationToken).ConfigureAwait(false) });
    }

    // ------------------------------------------------------------------ one-on-ones (FR-HRM-PRF-07)

    private static List<object> AgendaFrom(JsonDocument agenda) =>
        agenda.RootElement.EnumerateArray().Select(i => (object)new { text = i.GetProperty("text").GetString(), addedBy = i.GetProperty("addedBy").GetString() }).ToList();

    private static (List<Dictionary<string, string>>? Items, string? Error) NewAgenda(IReadOnlyList<string>? texts, string by, int existing)
    {
        var items = new List<Dictionary<string, string>>();
        foreach (var raw in texts ?? [])
        {
            var text = Trimmed(raw);
            if (text is null)
            {
                continue;
            }

            if (text.Length > MaxAgendaText || existing + items.Count >= MaxAgendaItems)
            {
                return (null, TalentRules.TextTooLong);
            }

            items.Add(new Dictionary<string, string>(StringComparer.Ordinal) { ["text"] = text, ["addedBy"] = by });
        }

        return (items, null);
    }

    public async Task<PeopleResult> PlanCheckInAsync(CheckInInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.CheckIns, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.EmployeeEmploymentId is null || input.MeetingDate is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["employeeEmploymentId"] = input.EmployeeEmploymentId is null ? ["errors.data.required"] : [],
                ["meetingDate"] = input.MeetingDate is null ? ["errors.data.required"] : [],
            }.Where(k => k.Value.Length > 0).ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal));
        }

        var employee = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == input.EmployeeEmploymentId && CurrentStatuses.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        if (employee is null)
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(employee.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var manager = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employee.Id && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).Select(a => a.ManagerEmploymentId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (manager is null || !mine.Contains(manager.Value))
        {
            return PeopleResult.Forbidden(TalentRules.NotYourTeam);
        }

        var (items, error) = NewAgenda(input.Agenda, "manager", 0);
        if (items is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["agenda"] = [error!] });
        }

        var now = clock.UtcNow;
        var row = new CheckIn
        {
            Id = Guid.CreateVersion7(now), CompanyId = employee.CompanyId, ManagerEmploymentId = manager.Value, EmployeeEmploymentId = employee.Id, MeetingDate = input.MeetingDate.Value,
            Agenda = JsonSerializer.SerializeToDocument(items), Status = "planned", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { checkInId = row.Id });
    }

    public async Task<PeopleResult> ChangeCheckInAsync(Guid id, CheckInChangeInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await Has(TalentPermissions.CheckIns, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        return await InTransactionAsync(null, async () =>
        {
            var row = await db.Set<CheckIn>().FirstOrDefaultAsync(c => c.Id == id && (mine.Contains(c.ManagerEmploymentId) || mine.Contains(c.EmployeeEmploymentId)), cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return PeopleResult.NotFound;
            }

            if (row.Status != "planned")
            {
                return PeopleResult.Conflict(TalentRules.CheckInDone);
            }

            var isManager = mine.Contains(row.ManagerEmploymentId);
            var by = isManager ? "manager" : "employee";
            var (added, error) = NewAgenda(input.AddAgenda, by, row.Agenda.RootElement.GetArrayLength());
            if (added is null)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["addAgenda"] = [error!] });
            }

            if (!isManager && (input.Notes is not null || input.Status is not null))
            {
                return PeopleResult.Forbidden();
            }

            var notes = Trimmed(input.Notes);
            if (notes is { Length: > TalentRules.MaxText })
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["notes"] = [TalentRules.TextTooLong] });
            }

            if (input.Status is not (null or "held" or "cancelled"))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["status"] = ["errors.data.invalid_value"] });
            }

            if (added.Count > 0)
            {
                var list = row.Agenda.RootElement.EnumerateArray().Select(i => JsonSerializer.Deserialize<Dictionary<string, string>>(i.GetRawText())!).ToList();
                list.AddRange(added);
                row.Agenda = JsonSerializer.SerializeToDocument(list);
            }

            if (notes is not null)
            {
                row.Notes = notes;
            }

            if (input.Status is { } status)
            {
                row.Status = status;
            }

            EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
            return new PeopleResult(PeopleOutcome.Done, Body: new { checkInId = row.Id, status = row.Status });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> MyCheckInsAsync(CancellationToken cancellationToken)
    {
        if (!await Has(TalentPermissions.CheckIns, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var mine = await MyEmploymentsAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Set<CheckIn>().AsNoTracking().Where(c => mine.Contains(c.ManagerEmploymentId) || mine.Contains(c.EmployeeEmploymentId)).OrderByDescending(c => c.MeetingDate).ThenByDescending(c => c.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync(rows.SelectMany(r => new[] { r.ManagerEmploymentId, r.EmployeeEmploymentId }).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r => new
            {
                id = r.Id, meetingDate = r.MeetingDate, status = r.Status, agenda = AgendaFrom(r.Agenda), notes = r.Notes, rowVersion = r.RowVersion,
                iAmManager = mine.Contains(r.ManagerEmploymentId),
                manager = new { employmentId = r.ManagerEmploymentId, name = people.GetValueOrDefault(r.ManagerEmploymentId)?.Name },
                employee = new { employmentId = r.EmployeeEmploymentId, employeeNo = people.GetValueOrDefault(r.EmployeeEmploymentId)?.No, name = people.GetValueOrDefault(r.EmployeeEmploymentId)?.Name },
            }).ToList(),
        });
    }
}
