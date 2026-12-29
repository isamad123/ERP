using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Names beside employee numbers on a task (FR-HRM-TFA-17, -53; R-3731). A name is judged person by person by the reader's field rules on the person's record
/// (<see cref="PersonNames"/>, R-533, R-601); where none is shown the number stands alone. What is shown goes to the access log. Only reads add names: the answer of a
/// command does not, so no phone receipt keeps one.
/// </summary>
internal sealed partial class TaskService
{
    /// <summary>A person on a task: the employment, its number and the name the reader may see (null otherwise).</summary>
    private sealed record Named(Guid EmploymentId, string EmployeeNo, string? Name);

    private Task<Dictionary<Guid, Named>> NamesAsync(IEnumerable<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.Distinct().ToList();
        return NamedAsync(db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)), ids.Count, ct);
    }

    /// <summary>The same for users who acted: the person's employment in the task's company (a current one first). A user without an employment has no name here.</summary>
    private async Task<Dictionary<Guid, Named>> ActorsAsync(IEnumerable<Guid?> userIds, Guid companyId, CancellationToken ct)
    {
        var users = userIds.OfType<Guid>().Distinct().ToList();
        if (users.Count == 0)
        {
            return [];
        }

        var rows = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef != null && users.Contains(e.UserRef.Value))
            .Select(e => new { e.Id, User = e.UserRef!.Value, e.CompanyId, e.Status }).ToListAsync(ct).ConfigureAwait(false);
        var chosen = rows.GroupBy(e => e.User).ToDictionary(g => g.Key,
            g => g.OrderBy(e => e.CompanyId == companyId ? 0 : 1).ThenBy(e => CurrentEmployment.Contains(e.Status) ? 0 : 1).ThenByDescending(e => e.Id).First().Id);
        var named = await NamesAsync(chosen.Values, ct).ConfigureAwait(false);
        return chosen.Where(c => named.ContainsKey(c.Value)).ToDictionary(c => c.Key, c => named[c.Value]);
    }

    private async Task<Dictionary<Guid, Named>> NamedAsync(IQueryable<Employment> employments, int count, CancellationToken ct)
    {
        if (count == 0)
        {
            return [];
        }

        var found = await employments.Select(e => new { e.Id, e.EmployeeNo, e.PersonId }).ToListAsync(ct).ConfigureAwait(false);
        var personIds = found.Select(e => e.PersonId).Distinct().ToList();
        var persons = await db.Set<Domain.Generated.Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToListAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(PersonAccess.Fields, PersonAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(persons, Source, ct).ConfigureAwait(false);
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var names = new Dictionary<Guid, string?>();
        for (var i = 0; i < persons.Count; i++)
        {
            names[persons[i].Id] = PersonNames.Display(persons[i], maps[i], shown);
        }

        if (shown.Count > 0)
        {
            await accessLog.RecordAsync(PersonAccess.Fields.Resource, null, [.. shown], "view", names.Values.Count(n => n is not null), ct).ConfigureAwait(false);
        }

        return found.ToDictionary(e => e.Id, e => new Named(e.Id, e.EmployeeNo, names.GetValueOrDefault(e.PersonId)));
    }

    /// <summary>Puts <c>name</c> into the entries of an array of a task's answer that carry an employment id.</summary>
    private async Task NameAsync(JsonObject body, CancellationToken ct, params string[] arrays)
    {
        var entries = arrays.SelectMany(a => body[a] is JsonArray list ? list.OfType<JsonObject>() : []).ToList();
        var named = await NamesAsync(entries.Select(e => e["employmentId"]!.GetValue<Guid>()), ct).ConfigureAwait(false);
        foreach (var e in entries)
        {
            e["name"] = named.GetValueOrDefault(e["employmentId"]!.GetValue<Guid>())?.Name;
        }
    }
}
