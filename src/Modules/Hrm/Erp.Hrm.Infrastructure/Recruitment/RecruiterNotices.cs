using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Domain.Generated;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>The events that tell the recruiter what a candidate did (part G12, B52, R-3644): the posting's title and who to tell, never anything about the candidate.</summary>
internal static class RecruiterNotices
{
    public static OutboxMessage Event(string type, string aggregateType, Guid aggregateId, DateTimeOffset now, Guid company, string postingTitle, Guid?[] people, string? decision) => new()
    {
        Id = Guid.CreateVersion7(now), OccurredAt = now, EventType = type, AggregateType = aggregateType, AggregateId = aggregateId,
        Payload = JsonSerializer.SerializeToDocument(new
        {
            company_id = company,
            posting_title = postingTitle,
            decision,
            recipients = people.Where(p => p is { } id && id != PublicRequestActor.SystemUserId).Distinct(),
            link = "/recruitment",
        }, JsonSerializerOptions.Web),
        Headers = JsonSerializer.SerializeToDocument(new { actor = PublicRequestActor.SystemUserId }, JsonSerializerOptions.Web),
    };
}
