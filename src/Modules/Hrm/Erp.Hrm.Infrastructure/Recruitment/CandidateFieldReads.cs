using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The per-application candidate field plan for the reads that show a candidate beside something else: the offers list, the hire prefill and the talent-pool lists (slice S1.66d, review
/// S1.66c M2, R-1317). A candidate's fields are shaped by the roles that grant the read and whose data scope covers one of the candidate's applications, never one map merged across
/// roles and companies (review S1.66 M3, R-611); a candidate with no application in the caller's view shows no personal field at all (fail closed).
/// </summary>
internal static class CandidateFieldReads
{
    /// <summary>The field access of each candidate (and every candidate merged into it): the most open of the maps of the candidate's applications in the caller's view; absent when none is in view.</summary>
    public static async Task<Dictionary<Guid, FieldAccessMap>> MapsAsync(
        HrmDbContext db, IFieldAccess fields, IDataScopeFilter scope, IReadOnlyCollection<Guid> candidateIds, CancellationToken ct)
    {
        var source = new DbContextScopeSource(db);
        var ids = candidateIds.Distinct().ToList();
        var rows = await scope.ApplyAsync(db.Set<JobApplication>().AsNoTracking().Where(a => ids.Contains(a.CandidateId)), ApplicationAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var inView = await rows.ToListAsync(ct).ConfigureAwait(false);
        if (inView.Count == 0)
        {
            return [];
        }

        var plan = await fields.PlanAsync(CandidateAccess.Fields, ApplicationAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(inView, source, ct).ConfigureAwait(false);
        return inView.Select((a, i) => (a.CandidateId, Map: maps[i])).GroupBy(x => x.CandidateId)
            .ToDictionary(g => g.Key, g => FieldAccessMap.Merge([.. g.Select(x => x.Map)]));
    }

    /// <summary>The candidate's values as the caller may see them: hidden fields removed, masked ones masked; a candidate without a map shows only the id.</summary>
    public static JsonObject Shape(JsonObject values, IReadOnlyDictionary<Guid, FieldAccessMap> maps, Guid candidateId)
    {
        if (!maps.TryGetValue(candidateId, out var map))
        {
            var empty = new JsonObject();
            if (values["id"] is { } id)
            {
                empty["id"] = id.DeepClone();
            }

            return empty;
        }

        return FieldShaping.Shape(values, CandidateAccess.Fields, map);
    }

    /// <summary>The fields of <paramref name="shaped"/> that a person would read in clear (for the access log): sensitive and not masked, as <see cref="FieldShaping.SensitiveShown"/> says.</summary>
    public static IReadOnlyList<string> Shown(IReadOnlyList<JsonObject> shaped, IReadOnlyList<FieldAccessMap> maps) => FieldShaping.SensitiveShown(shaped, CandidateAccess.Fields, maps);

    /// <summary>The name a shaped candidate shows: the parts that are visible, joined; null when neither name is visible.</summary>
    public static string? NameOf(JsonObject shaped)
    {
        var parts = new[] { shaped["firstName"]?.GetValue<string>(), shaped["lastName"]?.GetValue<string>() }.Where(p => !string.IsNullOrEmpty(p));
        var name = string.Join(' ', parts);
        return name.Length == 0 ? null : name;
    }
}
