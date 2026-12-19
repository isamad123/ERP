using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Engagement;

/// <summary>Audiences and neutral notices shared by the engagement service and its hourly job (slice S1.72c instalment 2).</summary>
internal static class EngagementSupport
{
    public static readonly string[] Current = ["active", "on_notice"];

    /// <summary>The employments of a company that meet an audience rule today (the S1.23 language; {} is everybody). A rule that does not parse reaches nobody.</summary>
    public static async Task<List<PolicyAttributes>> AudienceAsync(HrmDbContext db, IOrgStructure org, Guid companyId, JsonElement ruleJson, DateOnly today, CancellationToken ct)
    {
        var everyone = await PolicyAttributeReader.CompanyAttributesAsync(db, companyId, Current, today, ct).ConfigureAwait(false);
        if (ruleJson.ValueKind == JsonValueKind.Object && !ruleJson.EnumerateObject().Any())
        {
            return [.. everyone.Values];
        }

        var parsed = PublicationRules.ParseRule(ruleJson);
        if (parsed.Rule is not { } rule)
        {
            return [];
        }

        var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : new Dictionary<Guid, IReadOnlySet<Guid>>(await org.SubtreesAsync(roots, today, ct).ConfigureAwait(false));
        return [.. everyone.Values.Where(a => PolicyRules.Evaluate(rule, a, subtrees).Met)];
    }

    /// <summary>The user of each employment (an employment without a user cannot be told).</summary>
    public static async Task<Dictionary<Guid, Guid?>> UsersAsync(HrmDbContext db, IReadOnlyCollection<Guid> employmentIds, CancellationToken ct)
    {
        var ids = employmentIds.ToList();
        return await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).Select(e => new { e.Id, e.UserRef }).ToDictionaryAsync(e => e.Id, e => e.UserRef, ct).ConfigureAwait(false);
    }

    /// <summary>A notice carrying only the link and the kind: never a title, a question or a body (R-1553).</summary>
    public static void Notify(HrmDbContext db, string type, string aggregate, Guid aggregateId, Guid companyId, string link, Guid user, DateTimeOffset now, Guid actor, bool critical = false)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = aggregateId,
            ["company_id"] = companyId,
            ["link"] = link,
            ["critical"] = critical,
            ["user_id"] = user,
        };
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = type,
            AggregateType = aggregate,
            AggregateId = aggregateId,
            Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
    }

    /// <summary>
    /// The segment of a person for the one key a survey may be split by (review S1.72c-2 H1, H2): that single code and nothing else, so the four codes are never kept together and
    /// two breakdowns cannot be subtracted. A survey without a key keeps an empty segment.
    /// </summary>
    public static JsonDocument SegmentOf(PolicyAttributes a, string? key) => JsonSerializer.SerializeToDocument(key switch
    {
        "unit" => new Dictionary<string, string?> { ["unit"] = a.OrgUnitId?.ToString("D") },
        "location" => new Dictionary<string, string?> { ["location"] = a.LocationId?.ToString("D") },
        "grade" => new Dictionary<string, string?> { ["grade"] = a.GradeId?.ToString("D") },
        "employee_type" => new Dictionary<string, string?> { ["employee_type"] = a.EmployeeType },
        _ => new Dictionary<string, string?>(),
    });

    public static readonly string[] SegmentKeys = ["unit", "location", "grade", "employee_type"];
}
