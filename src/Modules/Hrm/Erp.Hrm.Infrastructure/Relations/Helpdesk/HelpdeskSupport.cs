using System.Text.Json;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Helpdesk;

/// <summary>Neutral notices of the helpdesk (slice S1.72c): the ticket number and a link, never the subject or a message (R-1453).</summary>
internal static class HelpdeskEvents
{
    public static void Notify(HrmDbContext db, string type, HelpdeskTicket t, IEnumerable<Guid> users, DateTimeOffset now, Guid actor)
    {
        foreach (var user in users.Distinct().Where(u => u != actor))
        {
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ticket_id"] = t.Id,
                ["ticket_no"] = t.TicketNo,
                ["company_id"] = t.CompanyId,
                ["status"] = t.Status,
                ["link"] = "/helpdesk/" + t.Id.ToString("D"),
                ["user_id"] = user,
            };
            db.Add(new OutboxMessage
            {
                Id = Guid.CreateVersion7(now),
                OccurredAt = now,
                EventType = type,
                AggregateType = Erp.Hrm.Contracts.Relations.HelpdeskNames.AggregateType,
                AggregateId = t.Id,
                Payload = JsonSerializer.SerializeToDocument(payload, JsonSerializerOptions.Web),
                Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
            });
        }
    }

    /// <summary>The active agents of a queue.</summary>
    public static Task<List<Guid>> AgentsAsync(HrmDbContext db, Guid queueId, CancellationToken ct) =>
        db.Set<HelpdeskQueueMember>().AsNoTracking().Where(m => m.QueueId == queueId && m.RemovedAt == null).Select(m => m.UserId).ToListAsync(ct);
}

/// <summary>Whether a person meets an audience or routing rule of the S1.23 language, today (slice S1.72c: routing of tickets, audience of articles).</summary>
internal static class HelpdeskAudience
{
    public static async Task<bool> MeetsAsync(HrmDbContext db, IOrgStructure org, Guid employmentId, JsonElement ruleJson, DateOnly today, CancellationToken ct)
    {
        if (ruleJson.ValueKind == JsonValueKind.Object && !ruleJson.EnumerateObject().Any())
        {
            return true; // {} means everybody
        }

        var parsed = PublicationRules.ParseRule(ruleJson);
        if (parsed.Rule is not { } rule)
        {
            return false;
        }

        var who = await PolicyAttributeReader.OneAsync(db, employmentId, today, ct).ConfigureAwait(false);
        if (who is null)
        {
            return false;
        }

        var roots = PolicyRules.SubtreeRoots(rule).Distinct().ToList();
        var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : new Dictionary<Guid, IReadOnlySet<Guid>>(await org.SubtreesAsync(roots, today, ct).ConfigureAwait(false));
        return PolicyRules.Evaluate(rule, who, subtrees).Met;
    }
}
